using System.Data;
using System.Globalization;
using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Contracts;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class InvoicingBillingService(
    AppDbContext db,
    CursorCodec cursors,
    IDataProtectionProvider dataProtection,
    IPrivateFileStorage files,
    IConfiguration configuration,
    TimeProvider timeProvider,
    IInvoiceProviderPort invoiceProvider,
    IInvoiceMarketplacePort? marketplace = null) : IInvoicingBillingService
{
    private const int WorkspaceCandidateScanBatchSize = 100_000;
    private readonly IDataProtector _taxProtector = dataProtection.CreateProtector("MarketplaceHub.InvoiceTaxIdentity.v1");
    private readonly IDataProtector _partyProtector = dataProtection.CreateProtector("MarketplaceHub.InvoicePartySnapshot.v1");


    public async Task<PageResult<InvoiceListView>> ListAsync(Guid tenantId, int limit, string? after, string? status, CancellationToken cancellationToken)
    {
        var afterId = Decode(after); var query = db.Invoices.AsNoTracking().Where(x => x.TenantId == tenantId
            && db.Orders.Any(order => order.TenantId == tenantId && order.Id == x.OrderId
                && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == order.ConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")))
            && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == x.ProviderConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")));
        if (afterId != Guid.Empty) query = query.Where(x => x.Id.CompareTo(afterId) > 0);
        if (!string.IsNullOrWhiteSpace(status) && Enum.TryParse<InvoiceStatus>(status, true, out var parsed)) query = query.Where(x => x.Status == parsed);
        var rows = await query.OrderBy(x => x.Id).Take(limit + 1).ToListAsync(cancellationToken); var orderIds = rows.Select(x => x.OrderId).Distinct().ToList();
        var numbers = await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId && orderIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.OrderNumber, cancellationToken);
        var packageIds = rows.Where(x => x.PackageId.HasValue).Select(x => x.PackageId!.Value).Distinct().ToArray();
        var marketplaceNumbers = packageIds.Length == 0
            ? new Dictionary<Guid, string?>()
            : await db.ShipmentPackages.AsNoTracking()
                .Where(x => x.TenantId == tenantId && packageIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.MarketplaceInvoiceNumber, cancellationToken);
        var hasMore = rows.Count > limit; var items = rows.Take(limit).Select(x => new InvoiceListView(x.Id, numbers.GetValueOrDefault(x.OrderId, "—"), x.InvoiceType, Status(x.Status), x.Currency, x.PayableTotal, ResolveInvoiceNumber(x.InvoiceNumber, x.PackageId is { } packageId ? marketplaceNumbers.GetValueOrDefault(packageId) : null), x.DueAt, x.CreatedAt, x.Version)).ToList();
        return new(items, hasMore ? cursors.Encode(rows[limit - 1].Id) : null, hasMore);
    }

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
            .Where(package => string.Equals(packagePlatforms.GetValueOrDefault(package.ConnectionId), "TRENDYOL", StringComparison.OrdinalIgnoreCase)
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
            if (connection?.PlatformCode == "SHOPIFY" && package.ExternalPackageId.StartsWith("order:", StringComparison.OrdinalIgnoreCase) && package.ExternalPackageId.EndsWith(":remainder", StringComparison.OrdinalIgnoreCase)) return null;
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
            return new InvoiceWorkspaceItemView(order.Id, package.Id, order.OrderNumber, customerName, order.OrderedAt, package.Status.ToString().ToUpperInvariant(), deliveredAt, dueAt, dueSoon, order.Currency, package.NetAmount > 0 ? package.NetAmount : order.NetAmount, orderLines.Count, image, package.CargoProviderExternalId, package.CargoTrackingNumber, invoice?.Id, invoiceStatus, ResolveInvoiceNumber(invoice?.InvoiceNumber, package.MarketplaceInvoiceNumber), InvoiceLabelPolicy.IsAwaitingInvoiceLabel(invoiceStatus), order.ShipmentAddressSnapshotJson, order.InvoiceAddressSnapshotJson, workspaceLines, invoice?.LastErrorCode, deliveryState?.Status ?? deliveryAttempt?.Status, deliveryState?.ExternalReference ?? deliveryAttempt?.ExternalReference, invoice is not null && invoiceDocumentIds.Contains(invoice.Id), connection?.PlatformCode ?? "TRENDYOL", connection?.DisplayName ?? "Trendyol", connection is not null && MarketplaceInvoiceCreationPolicy.IsEnabled(connection.PlatformCode, connection.SettingsJson), invoiceReadIssue?.Code, invoiceReadIssue?.Summary, connection?.Environment ?? "UNKNOWN", package.MarketplaceInvoiceUrl, ManualInvoiceStatus: InvoiceLabelPolicy.HandSetInvoiceStatus(package.ManualInvoiceStatus), InvoiceType: invoice?.InvoiceType);
        }).Where(x => x is not null).Select(x => x!).ToList();
    }

    // The menu counters of Faturalar (every open panel page asks, ~3,150 times a day on live in Nov 2026). The full scan
    // reads every candidate package with its order, invoice, delivery and return state, so its result is kept per tenant
    // while nothing it reads changed (WorkspaceSummaryStampAsync), at most WorkspaceSummaryCacheLifetime. What is kept
    // does not depend on the clock: the uninvoiced count and the delivery times of the packages still waiting for an
    // invoice, from which the due-soon count is taken at each request, so it moves with time exactly as before.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, WorkspaceSummaryCacheEntry> WorkspaceSummaryCache = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> WorkspaceSummaryGates = new();
    internal static readonly TimeSpan WorkspaceSummaryCacheLifetime = TimeSpan.FromMinutes(5);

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
        if (connection is null || connection.PlatformCode is not ("TRENDYOL" or "HEPSIBURADA" or "SHOPIFY" or "N11" or "PTTAVM"))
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

    public async Task<InvoiceWorkspacePageView> WorkspacePageAsync(Guid tenantId, InvoiceWorkspacePageQuery request, CancellationToken cancellationToken)
    {
        var pageSize = request.PageSize is 20 or 50 or 100 or 200 ? request.PageSize : 20;
        var requestedPage = Math.Max(1, request.PageNumber);
        var normalizedTab = NormalizeWorkspaceTab(request.Tab);
        // The İncelenecekler reasons are that tab's own "Fatura Durumu" values: the badges and the card count without them.
        var reviewFilter = request.InvoiceStatus?.Trim() is { } statusValue && IsReviewFilter(statusValue);
        var statusFreeRequest = request with { InvoiceStatus = null, PlatformCodes = null };
        var selectedPlatforms = (request.PlatformCodes ?? [])
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var search = request.Search?.Trim();
        if (search?.Length > 200) search = search[..200];
        // The panel's search key (TurkishSearchText.Key): Turkish case and the four i letters folded alike.
        var searchKey = string.IsNullOrWhiteSpace(search) ? null : TurkishSearchText.Key(search);

        var workspaceConnections = await ReadWorkspaceConnectionsAsync(tenantId, cancellationToken);
        if (workspaceConnections.Count == 0) return EmptyWorkspacePage(requestedPage, pageSize);

        var now = timeProvider.GetUtcNow();
        var from = request.From;
        var to = request.To;
        var selectedTotal = 0;
        var selectedUninvoiced = 0;
        var selectedInvoiced = 0;
        var selectedDueSoon = 0;
        var selectedReview = 0;
        // İptaller and İadeler (InvoiceNoInvoiceDuePolicy): their own counts, never part of İncelenecekler.
        var selectedCancelled = 0;
        var selectedReturns = 0;
        var hasPendingMarketplaceInvoices = false;
        var filteredCount = 0;
        var pageCandidates = new List<WorkspaceCandidate>(pageSize);
        var lastPageCandidates = new Queue<WorkspaceCandidate>(pageSize);
        var shipmentStatuses = new HashSet<string>(StringComparer.Ordinal);
        var cargoProviders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var invoiceStatuses = new HashSet<string>(StringComparer.Ordinal);
        var offset = (requestedPage - 1) * pageSize;
        var sortKey = request.Sort?.Trim().ToUpperInvariant();
        var sortedPool = sortKey is null or "" or "DELIVERY_DESC" ? null : new List<WorkspaceCandidate>();
        WorkspaceScanCursor? cursor = null;
        var platformFreeRequest = request with { PlatformCodes = null };
        var includeMarked = string.Equals(request.InvoiceStatus?.Trim(), InvoiceReviewPolicy.MarkedFilter, StringComparison.Ordinal);
        var platformCounts = workspaceConnections.Values.Select(connection => connection.PlatformCode).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(code => code, _ => 0, StringComparer.OrdinalIgnoreCase);

        while (true)
        {
            var candidates = await ReadWorkspaceCandidateBatchAsync(tenantId, workspaceConnections, cursor, now, includeCustomerName: searchKey is not null, cancellationToken, includeCancelled: true);
            if (candidates.Count == 0) break;

            foreach (var candidate in candidates)
            {
                // A cancelled package or order of an order that still needs (or holds) an invoice: no list shows it, as before.
                if (candidate.OutsideLists) continue;
                var platformSelected = selectedPlatforms.Count == 0 || selectedPlatforms.Contains(candidate.Connection.PlatformCode);
                // The tab badges count with the list's own filters (search, dates, shipment, cargo, invoice, action,
                // platform), each under its tab rule, so a badge always equals the list that tab shows.
                var otherFiltersMatch = MatchesWorkspaceFilters(candidate, platformFreeRequest, searchKey, from, to);
                // An İncelenecekler reason picked in "Fatura Durumu" narrows that tab's rows only; the badges and the card
                // count as without it (so the card always equals the unfiltered tab).
                var countMatch = reviewFilter ? MatchesWorkspaceFilters(candidate, statusFreeRequest, searchKey, from, to) : otherFiltersMatch;
                if (countMatch && platformSelected)
                {
                    // Each badge is its tab's own rule (MatchesWorkspaceTab), so a badge always equals its list.
                    if (MatchesWorkspaceTab(candidate, "UNINVOICED")) selectedUninvoiced++;
                    if (MatchesWorkspaceTab(candidate, "INVOICED")) selectedInvoiced++;
                    if (MatchesWorkspaceTab(candidate, "DUE_SOON")) selectedDueSoon++;
                    if (MatchesWorkspaceTab(candidate, InvoiceReviewPolicy.Tab)) selectedReview++;
                    if (MatchesWorkspaceTab(candidate, InvoiceNoInvoiceDuePolicy.CancelledTab)) selectedCancelled++;
                    if (MatchesWorkspaceTab(candidate, InvoiceNoInvoiceDuePolicy.ReturnsTab)) selectedReturns++;
                }
                if (platformSelected && !candidate.CancelledRow)
                {
                    selectedTotal++;
                    if (!string.Equals(candidate.Connection.PlatformCode, "SHOPIFY", StringComparison.OrdinalIgnoreCase)
                        && (candidate.CanCreateInvoice || candidate.InvoiceStatus is "FATURA_REDDEDILDI" or "FATURA_BELIRSIZ"))
                        hasPendingMarketplaceInvoices = true;
                }

                if (!candidate.CancelledRow || normalizedTab == InvoiceNoInvoiceDuePolicy.CancelledTab)
                {
                    shipmentStatuses.Add(candidate.Package.Status.ToString().ToUpperInvariant());
                    if (!string.IsNullOrWhiteSpace(candidate.Package.CargoProviderExternalId))
                        cargoProviders.Add(candidate.Package.CargoProviderExternalId.Trim());
                }
                // The "Fatura Durumu" options are the values the current tab's rows hold under the list's other filters, so
                // every option is reachable and none returns nothing by construction; İncelenecekler lists its reasons.
                if (MatchesWorkspaceTab(candidate, normalizedTab, includeMarked: true) && platformSelected
                    && MatchesWorkspaceFilters(candidate, statusFreeRequest, searchKey, from, to))
                {
                    invoiceStatuses.Add(normalizedTab == InvoiceReviewPolicy.Tab
                        ? IsReviewMarked(candidate) ? InvoiceReviewPolicy.MarkedFilter : InvoiceReviewPolicy.Filter(WorkspaceReviewReason(candidate)!)
                        : WorkspaceInvoiceDisplayStatus(candidate));
                    // The row's return chip (Tam İptal, Kısmi İptal, Tam İade, Kısmi İade) is a "Fatura Durumu" option too.
                    if (normalizedTab != InvoiceReviewPolicy.Tab && candidate.OrderClass.ReturnChip is { } chip)
                        invoiceStatuses.Add(InvoiceNoInvoiceDuePolicy.ReturnChipFilter(chip));
                }

                if (!otherFiltersMatch || !MatchesWorkspaceTab(candidate, normalizedTab, includeMarked)) continue;
                platformCounts[candidate.Connection.PlatformCode] = platformCounts.GetValueOrDefault(candidate.Connection.PlatformCode) + 1;
                if (!MatchesWorkspacePlatformFilter(request.PlatformCodes, candidate.Connection.PlatformCode)) continue;
                var resultIndex = filteredCount++;
                if (sortedPool is not null) { sortedPool.Add(candidate); continue; }
                if (resultIndex >= offset && pageCandidates.Count < pageSize) pageCandidates.Add(candidate);
                lastPageCandidates.Enqueue(candidate);
                if (lastPageCandidates.Count > pageSize) lastPageCandidates.Dequeue();
            }

            var last = candidates[^1];
            cursor = new(last.Package.StatusOccurredAt, last.Package.Id);
        }

        var totalPages = Math.Max(1, (int)Math.Ceiling(filteredCount / (double)pageSize));
        var pageNumber = Math.Min(requestedPage, totalPages);
        if (sortedPool is not null)
        {
            pageCandidates = (await OrderWorkspacePoolAsync(tenantId, sortedPool, sortKey!, cancellationToken)).Skip((pageNumber - 1) * pageSize).Take(pageSize).ToList();
        }
        else if (pageNumber != requestedPage)
        {
            var lastPageSize = filteredCount % pageSize;
            if (lastPageSize == 0 && filteredCount > 0) lastPageSize = pageSize;
            pageCandidates = lastPageCandidates.TakeLast(lastPageSize).ToList();
        }
        var items = await MaterializeWorkspacePageAsync(tenantId, pageCandidates, cancellationToken);
        // HiddenCount stays in the contract at 0 (Gizlenenler removed, 1 Dec 2026).
        return new(items, filteredCount, pageNumber, pageSize, totalPages, selectedUninvoiced, selectedInvoiced, selectedDueSoon, 0, selectedTotal, hasPendingMarketplaceInvoices,
            shipmentStatuses.Order(StringComparer.Ordinal).ToArray(), cargoProviders.Order(StringComparer.OrdinalIgnoreCase).ToArray(), invoiceStatuses.Order(StringComparer.Ordinal).ToArray(),
            platformCounts)
        { ReviewCount = selectedReview, CancelledCount = selectedCancelled, ReturnsCount = selectedReturns };
    }

    // Faturalar › İncelenecekler (InvoiceReviewPolicy): the one definition of a row that needs the owner's eyes. A problem
    // state of its invoice (the six that also raise bell notices) comes first, then the three row states no notice is raised
    // for: "İncelenecek" (Shopify), "İade Edildi, Fatura Kesilmez" and "İade Belgesi Gerekli".
    private static string? WorkspaceReviewReason(WorkspaceCandidate candidate)
    {
        // Owner's rule of 1 Dec 2026: an order that needs no sale invoice (every unit cancelled or returned, nothing issued)
        // is never a review item; it is listed in "İptal ve İade" (InvoiceNoInvoiceDuePolicy).
        if (candidate.NeedsNoInvoice) return null;
        if (WorkspaceProblem(candidate) is { } problem) return InvoiceProblemNoticePolicy.StateCode(problem);
        if (candidate.InvoiceStatus == InvoiceLabelPolicy.ShopifyUnconfirmedInvoiceLabel) return InvoiceReviewPolicy.ShopifyUnconfirmed;
        if (candidate.ReturnDocument is { } note && (note.Open || candidate.Mark?.ReasonKey == ReturnDocumentKey(note.Summary))) return InvoiceReviewPolicy.ReturnDocument;
        return null;
    }

    // The situation a mark is tied to: the reason, with the invoice's code for a problem state and the note's own words for
    // "İade Belgesi Gerekli" (a new return changes the note and so the situation).
    private static string? WorkspaceReviewKey(WorkspaceCandidate candidate)
    {
        var reason = WorkspaceReviewReason(candidate);
        return reason switch
        {
            null => null,
            InvoiceReviewPolicy.ReturnDocument => ReturnDocumentKey(candidate.ReturnDocument!.Summary),
            InvoiceReviewPolicy.ShopifyUnconfirmed or InvoiceReviewPolicy.FullyReturned => InvoiceReviewPolicy.ReasonKey(reason, null),
            _ => InvoiceReviewPolicy.ReasonKey(reason, candidate.Invoice?.LastErrorCode)
        };
    }

    internal static string ReturnDocumentKey(string summary) =>
        InvoiceReviewPolicy.ReasonKey(InvoiceReviewPolicy.ReturnDocument, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(summary)))[..16]);

    // A mark holds for the occurrence it was set on (review 1 Dec 2026, O-2): the same reason key AND the same invoice (none
    // for a row reason without one). A new invoice of the package refused with the same code is a new occurrence and is
    // listed again; a new refusal of the same invoice expires its mark on the save (InvoiceProblemNotices).
    private static bool IsReviewMarked(WorkspaceCandidate candidate) =>
        candidate.Mark is { } mark && WorkspaceReviewKey(candidate) is { } key && string.Equals(mark.ReasonKey, key, StringComparison.Ordinal)
        && mark.InvoiceId == candidate.Invoice?.Id;

    // In İncelenecekler and its card: a reason, and no mark that holds for it.
    private static bool IsWorkspaceReview(WorkspaceCandidate candidate) => WorkspaceReviewReason(candidate) is not null && !IsReviewMarked(candidate);

    private static bool IsReviewFilter(string value) =>
        value.StartsWith(InvoiceReviewPolicy.FilterPrefix, StringComparison.Ordinal) || value == InvoiceReviewPolicy.MarkedFilter;

    // The row's invoice problem (the panel's one definition, InvoiceProblemNoticePolicy.Classify through
    // InvoiceProblemNotices.StateOf, the same the bell notices read): the Sorunlu Faturalar card counts these rows and the
    // PROBLEM tab lists them, across the Faturalandırılmamış and Faturalandırılmış lists alike. A package without a panel
    // invoice has none (the bell never announces one either). Null: no problem.
    private static InvoiceProblemNoticePolicy.State? WorkspaceProblem(WorkspaceCandidate candidate) =>
        candidate.Invoice is { } invoice
            ? InvoiceProblemNotices.StateOf(invoice.Status, invoice.LastErrorCode, invoice.ExternalReference, invoice.DeliveryRetryAttempts, invoice.DeliveryRetryNextAt)
            : null;


    // Ties always fall back to the shipment date and package id so pages stay stable between requests.
    private static IEnumerable<WorkspaceCandidate> OrderWorkspaceCandidates(List<WorkspaceCandidate> candidates, string sort)
    {
        var byDelivery = candidates.OrderByDescending(candidate => candidate.Package.StatusOccurredAt).ThenBy(candidate => candidate.Package.Id);
        return sort switch
        {
            "DELIVERY_ASC" => candidates.OrderBy(candidate => candidate.Package.StatusOccurredAt).ThenBy(candidate => candidate.Package.Id),
            "ORDER_DESC" => candidates.OrderByDescending(candidate => candidate.Order.OrderedAt).ThenBy(candidate => candidate.Package.Id),
            "ORDER_ASC" => candidates.OrderBy(candidate => candidate.Order.OrderedAt).ThenBy(candidate => candidate.Package.Id),
            // By the day the panel created the invoice (owner, 26 Nov 2026): invoiced rows first, the rows without an
            // invoice after them by their order date.
            "INVOICE_DESC" => candidates.OrderBy(candidate => candidate.Invoice is null).ThenByDescending(candidate => candidate.Invoice?.CreatedAt ?? candidate.Order.OrderedAt).ThenBy(candidate => candidate.Package.Id),
            "INVOICE_ASC" => candidates.OrderBy(candidate => candidate.Invoice is null).ThenBy(candidate => candidate.Invoice?.CreatedAt ?? candidate.Order.OrderedAt).ThenBy(candidate => candidate.Package.Id),
            "DUE_ASC" => candidates.OrderBy(candidate => candidate.InvoiceDueAt == null).ThenBy(candidate => candidate.InvoiceDueAt).ThenBy(candidate => candidate.Package.Id),
            "AMOUNT_DESC" => candidates.OrderByDescending(candidate => candidate.Amount).ThenBy(candidate => candidate.Package.Id),
            "AMOUNT_ASC" => candidates.OrderBy(candidate => candidate.Amount).ThenBy(candidate => candidate.Package.Id),
            _ => byDelivery
        };
    }

    private async Task<IReadOnlyList<WorkspaceCandidate>> ReadWorkspaceCandidateBatchAsync(
        Guid tenantId,
        IReadOnlyDictionary<Guid, WorkspaceConnectionProjection> workspaceConnections,
        WorkspaceScanCursor? cursor,
        DateTimeOffset now,
        bool includeCustomerName,
        CancellationToken cancellationToken,
        IReadOnlyCollection<Guid>? onlyPackageIds = null,
        bool includeCancelled = false)
    {
        var operationalConnectionIds = workspaceConnections.Keys.ToArray();
        var shopifyConnectionIds = workspaceConnections.Values
            .Where(connection => string.Equals(connection.PlatformCode, "SHOPIFY", StringComparison.OrdinalIgnoreCase))
            .Select(connection => connection.Id)
            .ToArray();
        var trendyolConnectionIds = workspaceConnections.Values
            .Where(connection => string.Equals(connection.PlatformCode, "TRENDYOL", StringComparison.OrdinalIgnoreCase))
            .Select(connection => connection.Id)
            .ToArray();
        var sourceQuery =
            from package in db.ShipmentPackages.AsNoTracking()
            join order in db.Orders.AsNoTracking()
                on new { package.TenantId, package.OrderId } equals new { order.TenantId, OrderId = order.Id }
            where package.TenantId == tenantId
                && operationalConnectionIds.Contains(package.ConnectionId)
                // The "İptal ve İade" tab also reads the cancelled packages and orders; only those of an order that needs no
                // invoice are kept there (WorkspaceCandidate.OutsideLists), every other list leaves them out as before.
                && (includeCancelled || package.Status != ShipmentPackageStatus.Cancelled
                    && !DashboardMetricPolicy.InvoiceExcludedOrderStatuses.Contains((order.DerivedStatus ?? string.Empty).Trim().ToUpper()))
                && !(shopifyConnectionIds.Contains(package.ConnectionId)
                    && package.ExternalPackageId.StartsWith("order:")
                    && package.ExternalPackageId.EndsWith(":remainder"))
                && !(trendyolConnectionIds.Contains(package.ConnectionId)
                    && package.ExternalPackageId == "0"
                    && db.ShipmentPackages.Any(realPackage => realPackage.TenantId == tenantId
                        && realPackage.ConnectionId == package.ConnectionId
                        && realPackage.OrderId == package.OrderId
                        && realPackage.ExternalPackageId != "0"
                        && realPackage.ExternalPackageId != string.Empty))
                && (package.CreatedBy != "HEPSIBURADA_STATUS_FEED"
                    || db.PackageLineAllocations.Any(allocation => allocation.TenantId == tenantId && allocation.PackageId == package.Id)
                    || !db.ShipmentPackages.Any(otherPackage => otherPackage.TenantId == tenantId
                        && otherPackage.OrderId == package.OrderId
                        && otherPackage.Id != package.Id
                        && db.PlatformConnections.Any(otherConnection => otherConnection.TenantId == tenantId
                            && otherConnection.Id == otherPackage.ConnectionId
                            && (otherConnection.Status == "ACTIVE" || otherConnection.Status == "VERIFIED"))))
            select new { package, order };

        // The rows a mark names, read by the same rules as the list (a mark is made for what the list shows).
        if (onlyPackageIds is not null)
        {
            var only = onlyPackageIds.ToArray();
            sourceQuery = sourceQuery.Where(source => only.Contains(source.package.Id));
        }

        if (cursor is not null)
        {
            sourceQuery = sourceQuery.Where(source => source.package.StatusOccurredAt < cursor.StatusOccurredAt
                || (source.package.StatusOccurredAt == cursor.StatusOccurredAt && source.package.Id.CompareTo(cursor.PackageId) < 0));
        }

        var sourceRows = await sourceQuery
            .OrderByDescending(source => source.package.StatusOccurredAt)
            .ThenByDescending(source => source.package.Id)
            .Take(WorkspaceCandidateScanBatchSize)
            .Select(source => new WorkspaceCandidateSource(
                new WorkspacePackageProjection(
                    source.package.Id,
                    source.package.ExternalPackageId,
                    source.package.OrderId,
                    source.package.ConnectionId,
                    source.package.CargoProviderExternalId,
                    includeCustomerName ? source.package.CargoTrackingNumber : null,
                    source.package.Status,
                    source.package.RawStatus,
                    source.package.StatusOccurredAt,
                    source.package.MarketplaceInvoiceStatus,
                    includeCustomerName ? source.package.MarketplaceInvoiceNumber : null,
                    source.package.MarketplaceInvoiceUrl,
                    source.package.MarketplaceInvoiceObservedAt,
                    source.package.ManualInvoiceStatus),
                new WorkspaceOrderProjection(
                    source.order.Id,
                    includeCustomerName ? source.order.OrderNumber : string.Empty,
                    source.order.DerivedStatus,
                    source.order.OrderedAt,
                    includeCustomerName || source.package.MarketplaceInvoiceStatus == MarketplaceInvoiceStatus.Unknown
                        ? source.order.CustomerSnapshotJson
                        : "{}",
                    includeCustomerName ? source.order.ShipmentAddressSnapshotJson : "{}",
                    includeCustomerName ? source.order.InvoiceAddressSnapshotJson : "{}")))
            .ToListAsync(cancellationToken);
        if (sourceRows.Count == 0) return [];

        var packageIds = sourceRows.Select(source => source.Package.Id).ToArray();
        var orderIds = sourceRows.Select(source => source.Order.Id).Distinct().ToArray();
        var invoices = await db.Invoices.AsNoTracking()
            .Where(invoice => invoice.TenantId == tenantId && invoice.OriginalInvoiceId == null && invoice.SequencePurpose == "SALE"
                && ((invoice.PackageId != null && packageIds.Contains(invoice.PackageId.Value))
                    || (invoice.PackageId == null && orderIds.Contains(invoice.OrderId)))
                && db.PlatformConnections.Any(connection => connection.TenantId == tenantId
                    && connection.Id == invoice.ProviderConnectionId
                    && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")))
            .OrderByDescending(invoice => invoice.CreatedAt)
            .Select(invoice => new WorkspaceInvoiceProjection(invoice.Id, invoice.OrderId, invoice.PackageId, invoice.Status, invoice.InvoiceNumber, invoice.LastErrorCode, invoice.ExternalReference, invoice.CreatedAt,
                null,
                false,
                invoice.DeliveryRetryAttempts,
                invoice.DeliveryRetryNextAt,
                invoice.InvoiceType))
            .ToListAsync(cancellationToken);
        var selectedInvoiceIds = invoices.Select(invoice => invoice.Id).Distinct().ToArray();
        var packageDeliveryStates = selectedInvoiceIds.Length == 0
            ? []
            : await db.MarketplaceDeliveryStates.AsNoTracking()
                .Where(state => state.TenantId == tenantId && selectedInvoiceIds.Contains(state.InvoiceId)
                    && state.PackageId != null && packageIds.Contains(state.PackageId.Value))
                .Select(state => new { state.InvoiceId, PackageId = state.PackageId!.Value, state.Status, state.UpdatedAt })
                .ToListAsync(cancellationToken);
        var packageDeliveryAttempts = selectedInvoiceIds.Length == 0
            ? []
            : await db.MarketplaceDeliveries.AsNoTracking()
                .Where(attempt => attempt.TenantId == tenantId && selectedInvoiceIds.Contains(attempt.InvoiceId)
                    && attempt.PackageId != null && packageIds.Contains(attempt.PackageId.Value))
                .Select(attempt => new { attempt.InvoiceId, PackageId = attempt.PackageId!.Value, attempt.Status, attempt.AttemptNumber })
                .ToListAsync(cancellationToken);
        var invoicesByPackage = invoices.Where(invoice => invoice.PackageId.HasValue)
            .GroupBy(invoice => invoice.PackageId!.Value)
            .ToDictionary(group => group.Key, group => group.First());
        var invoicesByOrder = invoices.Where(invoice => !invoice.PackageId.HasValue)
            .GroupBy(invoice => invoice.OrderId)
            .ToDictionary(group => group.Key, group => group.First());
        // Owner's rule of 6 Nov 2026: an order whose every unit came back gets no sale invoice and leaves the lists of
        // work; a partly returned one stays, invoiced for its kept units (InvoiceSaleReturns).
        var returnStates = await InvoiceSaleReturns.StatesAsync(db, tenantId, orderIds, cancellationToken);
        // Owner's rule of 1 Dec 2026 (InvoiceNoInvoiceDuePolicy): the orders of the batch whose every line was cancelled, or
        // that keep no current package that is not cancelled. Most orders are neither, so only those are read back.
        var cancelledOrderIds = await NoInvoiceDueCancelledOrderIdsAsync(tenantId, orderIds, cancellationToken);
        // İadeler: the orders the owner moved there by hand (InvoiceReturnMove).
        var movedOrderIds = (await db.InvoiceReturnMoves.AsNoTracking()
                .Where(move => move.TenantId == tenantId && orderIds.Contains(move.OrderId)).Select(move => move.OrderId).ToListAsync(cancellationToken))
            .ToHashSet();
        // İncelenecekler (InvoiceReviewPolicy): the owner's marks of these packages, and the "İade Belgesi Gerekli" notes of
        // their invoices (open, or resolved by a mark: the mark keeps the row findable while the note says the same).
        var marks = (await db.InvoiceReviewMarks.AsNoTracking()
                .Where(mark => mark.TenantId == tenantId && packageIds.Contains(mark.PackageId))
                .ToListAsync(cancellationToken))
            .ToDictionary(mark => mark.PackageId);
        var returnDocumentKeys = selectedInvoiceIds.ToDictionary(InvoiceAdjustmentTracking.ReturnDocumentIssueKey, id => id);
        var returnDocumentKeyList = returnDocumentKeys.Keys.ToArray();
        var returnDocuments = returnDocumentKeyList.Length == 0
            ? new Dictionary<Guid, ReturnDocumentNote>()
            : (await db.OperationalIssues.AsNoTracking()
                    .Where(issue => issue.TenantId == tenantId && returnDocumentKeyList.Contains(issue.DedupeKey))
                    .Select(issue => new { issue.DedupeKey, issue.Summary, issue.Status })
                    .ToListAsync(cancellationToken))
                .ToDictionary(issue => returnDocumentKeys[issue.DedupeKey], issue => new ReturnDocumentNote(issue.Summary, issue.Status != IssueStatus.Resolved));

        return sourceRows.Select(source =>
        {
            var package = source.Package;
            var order = source.Order;
            var connection = workspaceConnections[package.ConnectionId];
            var selectedInvoice = invoicesByPackage.GetValueOrDefault(package.Id) ?? invoicesByOrder.GetValueOrDefault(order.Id);
            var invoice = selectedInvoice is null ? null : selectedInvoice with
            {
                CurrentDeliveryStateStatus = packageDeliveryStates
                    .Where(state => state.InvoiceId == selectedInvoice.Id && state.PackageId == package.Id)
                    .OrderByDescending(state => state.UpdatedAt).Select(state => state.Status).FirstOrDefault(),
                HasConfirmedHistoricalAttempt = packageDeliveryAttempts.Any(attempt => attempt.InvoiceId == selectedInvoice.Id
                    && attempt.PackageId == package.Id && attempt.Status == "CONFIRMED")
            };
            var returnState = returnStates.GetValueOrDefault(order.Id);
            var orderClass = WorkspaceOrderClassOf(package, order, invoice, returnState, cancelledOrderIds, movedOrderIds);
            var invoiceStatus = orderClass.OrderCancelled && orderClass.NothingIssued ? InvoiceNoInvoiceDuePolicy.CancelledLabel : WorkspaceInvoiceStatus(package, order, invoice, connection);
            var deliveredAt = package.Status == ShipmentPackageStatus.Delivered ? package.StatusOccurredAt : (DateTimeOffset?)null;
            var dueSoon = InvoiceLabelPolicy.IsAwaitingInvoiceLabel(invoiceStatus) && deliveredAt is not null
                && now >= deliveredAt.Value.AddDays(DashboardMetricPolicy.InvoiceReminderStartDays);
            return new WorkspaceCandidate(
                package,
                order,
                connection,
                invoice,
                invoiceStatus,
                InvoiceLabelPolicy.IsAwaitingInvoiceLabel(invoiceStatus),
                dueSoon,
                deliveredAt,
                deliveredAt?.AddDays(DashboardMetricPolicy.InvoiceDueDays),
                0m,
                includeCustomerName ? InvoiceWorkspaceCustomerName(order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson, order.ShipmentAddressSnapshotJson) : string.Empty,
                connection.InvoiceCreationEnabled,
                returnState,
                marks.GetValueOrDefault(package.Id),
                invoice is null ? null : returnDocuments.GetValueOrDefault(invoice.Id),
                orderClass,
                package.Status == ShipmentPackageStatus.Cancelled || !DashboardMetricPolicy.IsInvoiceEligibleOrder(order.DerivedStatus));
        }).ToList();
    }

    private sealed record ReturnDocumentNote(string Summary, bool Open);

    // The orders (of the given ones) InvoiceNoInvoiceDuePolicy calls cancelled from their lines and packages.
    private Task<HashSet<Guid>> NoInvoiceDueCancelledOrderIdsAsync(Guid tenantId, Guid[] orderIds, CancellationToken cancellationToken) =>
        InvoiceNoInvoiceDueReader.CancelledOrderIdsAsync(db, tenantId, orderIds, cancellationToken);

    // A row's place among the Faturalar classes (InvoiceNoInvoiceDuePolicy, owner 1 Dec 2026): read once per row and used by
    // every tab, count, chip, the İncelenecekler exclusion and the invoice warning.
    // OrderCancelled: every line cancelled. NothingIssued: no invoice issued or on its way. HasInvoice: one issued or held by
    // the marketplace (neither is true while an outcome is unknown). NoInvoiceDue: cancelled or fully returned with nothing
    // issued (left out of İncelenecekler; the warning before invoicing).
    private sealed record WorkspaceOrderClass(bool OrderCancelled, InvoiceSaleReturnScope ReturnScope, bool HasInvoice, bool NothingIssued, bool MovedToReturns)
    {
        public static readonly WorkspaceOrderClass None = new(false, InvoiceSaleReturnScope.None, false, true, false);

        public NoInvoiceDueKind NoInvoiceDue => !NothingIssued ? NoInvoiceDueKind.None
            : OrderCancelled ? NoInvoiceDueKind.Cancelled
            : ReturnScope == InvoiceSaleReturnScope.Full ? NoInvoiceDueKind.Returned : NoInvoiceDueKind.None;

        public bool InReturns => InvoiceNoInvoiceDuePolicy.InReturns(ReturnScope, HasInvoice, MovedToReturns);

        public string? ReturnChip => OrderCancelled ? null : InvoiceNoInvoiceDuePolicy.ReturnChip(ReturnScope, HasInvoice, NothingIssued);
    }

    private static WorkspaceOrderClass WorkspaceOrderClassOf(WorkspacePackageProjection package, WorkspaceOrderProjection order, WorkspaceInvoiceProjection? invoice,
        InvoiceSaleReturnState? returnState, IReadOnlySet<Guid> cancelledOrderIds, IReadOnlySet<Guid> movedOrderIds)
    {
        var cancelled = cancelledOrderIds.Contains(order.Id);
        var scope = returnState?.Scope ?? InvoiceSaleReturnScope.None;
        var orderKind = InvoiceNoInvoiceDuePolicy.OrderKind(order.DerivedStatus, hasCurrentActivePackage: !cancelled, everyLineCancelled: cancelled, scope);
        var marketplaceHolds = InvoiceLabelPolicy.ManualInvoiceLabel(package.ManualInvoiceStatus) is { } manual
            ? manual == "FATURA_KONTROLDE"
            : package.MarketplaceInvoiceStatus is MarketplaceInvoiceStatus.Invoiced or MarketplaceInvoiceStatus.Received;
        var nothingIssued = InvoiceNoInvoiceDuePolicy.NothingIssued(invoice?.Status, invoice?.ExternalReference, invoice?.InvoiceNumber,
            invoice is not null && InvoiceProblemNotices.ProvenNotIssued(invoice.Status, invoice.LastErrorCode, invoice.ExternalReference), marketplaceHolds);
        var hasInvoice = InvoiceNoInvoiceDuePolicy.HasInvoice(invoice?.ExternalReference, invoice?.InvoiceNumber, marketplaceHolds);
        return new(orderKind == NoInvoiceDueKind.Cancelled, scope, hasInvoice, nothingIssued, movedOrderIds.Contains(order.Id));
    }

    private async Task<IReadOnlyDictionary<Guid, WorkspaceConnectionProjection>> ReadWorkspaceConnectionsAsync(
        Guid tenantId,
        CancellationToken cancellationToken)
    {
        var connections = await db.PlatformConnections.AsNoTracking()
            .Where(connection => connection.TenantId == tenantId
                && InvoiceWorkspaceMarketplacePolicy.PlatformCodes.Contains(connection.PlatformCode)
                && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED"))
            .Select(connection => new { connection.Id, connection.PlatformCode, connection.DisplayName, connection.Environment, connection.SettingsJson })
            .ToListAsync(cancellationToken);

        return connections.ToDictionary(
            connection => connection.Id,
            connection => new WorkspaceConnectionProjection(
                connection.Id,
                connection.PlatformCode,
                connection.DisplayName,
                MarketplaceInvoiceCreationPolicy.IsEnabled(connection.PlatformCode, connection.SettingsJson),
                connection.Environment));
    }

    // includeMarked: İncelenecekler also lists the rows marked handled for their current reason (its "Çözüldü Olarak
    // İşaretlenenler" filter); otherwise they have left the tab.
    // Owner, 1 Dec 2026 evening: İptaller (every line cancelled) and İadeler (an invoice and returns, or moved by hand) are
    // their own lists; a returned order without an invoice stays in Fatura Bekliyor with its chip. Gizlenenler is gone
    // (owner: "Gizlenenleri kaldır"): a package once hidden is listed again where it belongs.
    private static bool MatchesWorkspaceTab(WorkspaceCandidate candidate, string normalizedTab, bool includeMarked = false) =>
        normalizedTab switch
        {
            // A cancelled package or order is only in İptaller (no other list shows it, as before).
            _ when candidate.CancelledRow => normalizedTab == InvoiceNoInvoiceDuePolicy.CancelledTab,
            "ALL" => true,
            InvoiceNoInvoiceDuePolicy.CancelledTab => candidate.OrderClass.OrderCancelled,
            InvoiceNoInvoiceDuePolicy.ReturnsTab => !candidate.OrderClass.OrderCancelled && candidate.OrderClass.InReturns,
            "INVOICED" => !candidate.OrderClass.OrderCancelled
                && !IsWorkspaceInvoiceUninvoiced(candidate.InvoiceStatus, candidate.CanCreateInvoice, HasMarketplaceInvoiceObservation(candidate)),
            "DUE_SOON" => candidate.IsDueSoon && !candidate.OrderClass.MovedToReturns,
            InvoiceReviewPolicy.Tab => includeMarked ? WorkspaceReviewReason(candidate) is not null : IsWorkspaceReview(candidate),
            _ => !candidate.OrderClass.OrderCancelled && !candidate.OrderClass.MovedToReturns
                && IsWorkspaceInvoiceUninvoiced(candidate.InvoiceStatus, candidate.CanCreateInvoice, HasMarketplaceInvoiceObservation(candidate))
        };

    // The tab a link names: PROBLEM (İncelenecekler's first name) → REVIEW, the afternoon's single "İptal ve İade" → İptaller,
    // the removed Gizlenenler → Tümü; anything unknown → Fatura Bekliyor.
    internal static string NormalizeWorkspaceTab(string? tab)
    {
        var requested = tab?.Trim().ToUpperInvariant() ?? string.Empty;
        return requested switch
        {
            InvoiceReviewPolicy.LegacyTab => InvoiceReviewPolicy.Tab,
            InvoiceNoInvoiceDuePolicy.LegacyTab => InvoiceNoInvoiceDuePolicy.CancelledTab,
            "HIDDEN" => "ALL",
            "ALL" or "INVOICED" or "DUE_SOON" or InvoiceReviewPolicy.Tab or InvoiceNoInvoiceDuePolicy.CancelledTab or InvoiceNoInvoiceDuePolicy.ReturnsTab => requested,
            _ => "UNINVOICED"
        };
    }

    // Every list filter except the tab.
    private static bool MatchesWorkspaceFilters(
        WorkspaceCandidate candidate,
        InvoiceWorkspacePageQuery request,
        string? searchKey,
        DateTimeOffset? from,
        DateTimeOffset? to)
    {
        var shipmentMatch = string.IsNullOrWhiteSpace(request.ShipmentStatus) || request.ShipmentStatus == "ALL"
            || string.Equals(candidate.Package.Status.ToString(), request.ShipmentStatus, StringComparison.OrdinalIgnoreCase);
        var cargoMatch = string.IsNullOrWhiteSpace(request.CargoProviderName) || request.CargoProviderName == "ALL"
            || string.Equals(candidate.Package.CargoProviderExternalId?.Trim(), request.CargoProviderName.Trim(), StringComparison.OrdinalIgnoreCase);
        var invoiceStatus = request.InvoiceStatus?.Trim();
        var invoiceMatch = string.IsNullOrWhiteSpace(invoiceStatus) || invoiceStatus == "ALL"
            || (invoiceStatus == InvoiceReviewPolicy.MarkedFilter
                ? IsReviewMarked(candidate)
                : invoiceStatus.StartsWith(InvoiceNoInvoiceDuePolicy.ReturnChipFilterPrefix, StringComparison.Ordinal)
                    ? candidate.OrderClass.ReturnChip is { } rowChip && InvoiceNoInvoiceDuePolicy.ReturnChipFilter(rowChip) == invoiceStatus
                : invoiceStatus.StartsWith(InvoiceReviewPolicy.FilterPrefix, StringComparison.Ordinal)
                    ? IsWorkspaceReview(candidate) && InvoiceReviewPolicy.Filter(WorkspaceReviewReason(candidate)!) == invoiceStatus
                    : string.Equals(WorkspaceInvoiceDisplayStatus(candidate), invoiceStatus, StringComparison.OrdinalIgnoreCase));
        var actionMatch = WorkspaceMatchesInvoiceAction(candidate, request.InvoiceAction, request.ProviderHasCredential);
        var platformMatch = MatchesWorkspacePlatformFilter(request.PlatformCodes, candidate.Connection.PlatformCode);
        var dateMatch = (!from.HasValue || candidate.Order.OrderedAt >= from.Value)
            && (!to.HasValue || candidate.Order.OrderedAt <= to.Value);
        // SEC-009: READONLY (SearchPersonalData false) does not search the buyer's name.
        var searchMatch = searchKey is null || new[] { candidate.Order.OrderNumber, request.SearchPersonalData ? candidate.CustomerName : null, candidate.InvoiceNumber, candidate.Package.CargoTrackingNumber }
            .Any(value => value is not null && TurkishSearchText.Key(value).Contains(searchKey, StringComparison.Ordinal));
        return platformMatch && shipmentMatch && cargoMatch && invoiceMatch && actionMatch && dateMatch && searchMatch;
    }

    // An invoice that was issued sits with the invoiced ones while it is being sent to the marketplace; one that could
    // not be issued or could not be delivered (its reason shown) stays with those that have no invoice. So does a
    // "Faturası Mevcut" the marketplace has not confirmed: that label comes from the customer snapshot alone, a
    // confirmed one carries the marketplace observation and is handled by the first condition. An n11 / PTT AVM /
    // Pazarama order the marketplace cannot verify (a seller-panel upload is invisible to its API) also waits here
    // until the panel delivers an invoice for it or the seller marks it uploaded.
    internal static bool IsWorkspaceInvoiceUninvoiced(string invoiceStatus, bool canCreateInvoice, bool marketplaceInvoicePresent = false) =>
        !marketplaceInvoicePresent && (canCreateInvoice
            || invoiceStatus is "FATURA_REDDEDILDI" or "FATURA_BELIRSIZ" or "FATURA_KONTROLDE" or "FATURA_PLATFORMA_AKTARILMADI"
                or InvoiceLabelPolicy.UnverifiedInvoiceLabel or InvoiceLabelPolicy.ShopifyUnconfirmedInvoiceLabel
                or InvoiceLabelPolicy.InvoiceNeedsReviewLabel);

    // Evidence that the package holds an invoice outside a panel invoice record. A status the seller set by hand
    // (Shopify "Faturası yüklendi" / "Fatura bekliyor") decides; otherwise the marketplace's own observation does.
    private static bool HasMarketplaceInvoiceObservation(WorkspaceCandidate candidate) =>
        InvoiceLabelPolicy.ManualInvoiceLabel(candidate.Package.ManualInvoiceStatus) is { } manual
            ? manual == "FATURA_KONTROLDE"
            : candidate.Package.MarketplaceInvoiceStatus is MarketplaceInvoiceStatus.Invoiced or MarketplaceInvoiceStatus.Received;

    internal static bool MatchesWorkspacePlatformFilter(IReadOnlyList<string>? platformCodes, string candidatePlatformCode) =>
        platformCodes is null || platformCodes.Count == 0 || platformCodes.Any(platform =>
            string.Equals(platform?.Trim(), candidatePlatformCode, StringComparison.OrdinalIgnoreCase));

    private async Task<IReadOnlyList<InvoiceWorkspaceItemView>> MaterializeWorkspacePageAsync(Guid tenantId, IReadOnlyList<WorkspaceCandidate> candidates, CancellationToken cancellationToken)
    {
        if (candidates.Count == 0) return [];
        var orderIds = candidates.Select(candidate => candidate.Order.Id).Distinct().ToArray();
        var packageIds = candidates.Select(candidate => candidate.Package.Id).ToArray();
        var lines = await db.OrderLines.AsNoTracking()
            .Where(line => line.TenantId == tenantId && orderIds.Contains(line.OrderId))
            .ToListAsync(cancellationToken);
        var orderSnapshots = await db.Orders.AsNoTracking()
            .Where(order => order.TenantId == tenantId && orderIds.Contains(order.Id))
            .Select(order => new
            {
                order.Id,
                order.ConnectionId,
                order.ExternalOrderId,
                order.OrderNumber,
                order.OrderedAt,
                order.Currency,
                order.NetAmount,
                order.CustomerSnapshotJson,
                order.InvoiceAddressSnapshotJson,
                order.ShipmentAddressSnapshotJson
            })
            .ToDictionaryAsync(order => order.Id, cancellationToken);
        var packageDetails = await db.ShipmentPackages.AsNoTracking()
            .Where(package => package.TenantId == tenantId && packageIds.Contains(package.Id))
            .Select(package => new { package.Id, package.ExternalPackageId, package.NetAmount, package.CargoTrackingNumber, package.MarketplaceInvoiceNumber, package.MarketplaceInvoiceUrl })
            .ToDictionaryAsync(package => package.Id, cancellationToken);
        var previousPlatformReferences = await db.MarketplaceInvoiceReferenceHistories.AsNoTracking()
            .Where(reference => reference.TenantId == tenantId && packageIds.Contains(reference.PackageId))
            .OrderByDescending(reference => reference.ChangedAt)
            .Select(reference => new { reference.PackageId, reference.InvoiceNumber, reference.InvoiceUrl, reference.ChangeReason, reference.ChangedAt })
            .ToListAsync(cancellationToken);
        var previousPlatformReferencesByPackage = previousPlatformReferences
            .GroupBy(reference => reference.PackageId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<MarketplaceInvoiceReferenceHistoryView>)group
                .Select(reference => new MarketplaceInvoiceReferenceHistoryView(reference.InvoiceNumber, reference.InvoiceUrl, reference.ChangeReason, reference.ChangedAt))
                .ToArray());
        var catalog = await OrderLineCatalog.LoadAsync(db, tenantId, lines, line => orderSnapshots.TryGetValue(line.OrderId, out var lineOrder) ? lineOrder.ConnectionId : null, cancellationToken);
        var linesByOrder = lines.GroupBy(line => line.OrderId).ToDictionary(group => group.Key, group => group.ToList());

        var invoiceIds = candidates.Where(candidate => candidate.Invoice is not null).Select(candidate => candidate.Invoice!.Id).Distinct().ToArray();
        var invoiceDocumentIds = invoiceIds.Length == 0
            ? new HashSet<Guid>()
            : (await db.InvoiceDocuments.AsNoTracking().Where(document => document.TenantId == tenantId && invoiceIds.Contains(document.InvoiceId))
                .Select(document => document.InvoiceId).Distinct().ToListAsync(cancellationToken)).ToHashSet();
        var deliveredLinks = invoiceIds.Length == 0
            ? new Dictionary<Guid, string>()
            : (await db.InvoiceDocuments.AsNoTracking()
                .Where(document => document.TenantId == tenantId && invoiceIds.Contains(document.InvoiceId) && document.PermanentUrl != null)
                .OrderByDescending(document => document.CreatedAt)
                .Select(document => new { document.InvoiceId, document.PermanentUrl })
                .ToListAsync(cancellationToken))
                .GroupBy(document => document.InvoiceId)
                .ToDictionary(group => group.Key, group => group.First().PermanentUrl!);
        var manualInvoiceDocuments = await db.ManualOrderInvoiceDocuments.AsNoTracking()
            .Where(document => document.TenantId == tenantId && orderIds.Contains(document.OrderId) && document.Status == "ACTIVE")
            .OrderByDescending(document => document.CreatedAt)
            .Select(document => new { document.Id, document.OrderId, document.DocumentType, document.DocumentUrl, document.InvoiceNumber, document.IssuedAt })
            .ToListAsync(cancellationToken);
        var manualInvoiceDocumentIds = manualInvoiceDocuments.Select(document => document.Id).ToArray();
        var manualInvoiceDeliveryStates = manualInvoiceDocumentIds.Length == 0
            ? []
            : await db.ManualOrderInvoiceDeliveryStates.AsNoTracking()
                .Where(state => state.TenantId == tenantId && manualInvoiceDocumentIds.Contains(state.DocumentId) && packageIds.Contains(state.PackageId))
                .Select(state => new { state.DocumentId, state.PackageId, state.Status, state.ErrorCode, state.UpdatedAt })
                .ToListAsync(cancellationToken);
        var deliveryStates = invoiceIds.Length == 0
            ? []
            : await db.MarketplaceDeliveryStates.AsNoTracking()
                .Where(state => state.TenantId == tenantId && invoiceIds.Contains(state.InvoiceId))
                .Select(state => new { state.InvoiceId, state.PackageId, state.Status, state.ExternalReference, state.UpdatedAt, state.ExternalIdempotencyKey, state.InvoiceLink })
                .ToListAsync(cancellationToken);
        var deliveryAttempts = invoiceIds.Length == 0
            ? []
            : await db.MarketplaceDeliveries.AsNoTracking()
                .Where(attempt => attempt.TenantId == tenantId && invoiceIds.Contains(attempt.InvoiceId))
                .Select(attempt => new { attempt.InvoiceId, attempt.PackageId, attempt.Status, attempt.ExternalReference, attempt.AttemptNumber })
                .ToListAsync(cancellationToken);
        var invoiceReadIssueKeys = candidates.SelectMany(candidate =>
        {
            var keys = new List<string> { $"trendyol-invoice-package-read:{candidate.Package.ConnectionId}:{candidate.Package.Id}" };
            if (orderSnapshots.TryGetValue(candidate.Order.Id, out var order)
                && !string.IsNullOrWhiteSpace(order.ExternalOrderId))
                keys.Add($"order-invoice-reconciliation:{order.ConnectionId}:{order.ExternalOrderId}");
            return keys;
        }).Distinct().ToArray();
        var invoiceReadIssues = invoiceReadIssueKeys.Length == 0
            ? new Dictionary<string, (string Code, string Summary)>(StringComparer.Ordinal)
            : (await db.OperationalIssues.AsNoTracking()
                .Where(issue => issue.TenantId == tenantId && issue.Status == IssueStatus.Open
                    && invoiceReadIssueKeys.Contains(issue.DedupeKey))
                .Select(issue => new { issue.DedupeKey, issue.Code, issue.Summary })
                .ToListAsync(cancellationToken))
                .ToDictionary(issue => issue.DedupeKey, issue => (issue.Code, issue.Summary), StringComparer.Ordinal);
        var deliveryRetries = await InvoiceDeliveryRetryReader.LoadAsync(db, tenantId, invoiceIds, timeProvider.GetUtcNow(), cancellationToken);
        var returnDocumentNotes = await InvoiceAdjustmentTracking.ReturnDocumentNotesAsync(db, tenantId, invoiceIds, cancellationToken);
        var keptShares = await KeptAmountSharesAsync(tenantId, candidates, lines, cancellationToken);

        return candidates.Select(candidate =>
        {
            var orderSnapshotsForItem = orderSnapshots.GetValueOrDefault(candidate.Order.Id);
            var packageDetailsForItem = packageDetails.GetValueOrDefault(candidate.Package.Id);
            var customerName = orderSnapshotsForItem is null
                ? candidate.CustomerName
                : InvoiceWorkspaceCustomerName(orderSnapshotsForItem.CustomerSnapshotJson, orderSnapshotsForItem.InvoiceAddressSnapshotJson, orderSnapshotsForItem.ShipmentAddressSnapshotJson);
            // Owner, 1 Dec 2026: a cancelled line is not removed; it is listed (struck through, as on Siparişler) after the lines
            // still ordered, with Quantity 0 for a line cancelled whole, and it is left out of the count and the amount.
            var allOrderLines = (linesByOrder.GetValueOrDefault(candidate.Order.Id) ?? [])
                .OrderBy(line => OrderLinePresentationPolicy.HasActiveQuantity(line.OrderedQuantity, line.CancelledQuantity) ? 0 : 1).ToList();
            var orderLines = allOrderLines
                .Where(line => OrderLinePresentationPolicy.HasActiveQuantity(line.OrderedQuantity, line.CancelledQuantity))
                .ToList();
            var returnedByLine = candidate.ReturnState?.ReturnedByLine;
            var workspaceLines = allOrderLines.Select(line => new InvoiceWorkspaceLineView(
                line.Sku,
                line.Barcode,
                line.TitleSnapshot,
                OrderLinePresentationPolicy.ActiveQuantity(line.OrderedQuantity, line.CancelledQuantity),
                line.UnitPrice,
                line.VatRate,
                WorkspaceLineImage(catalog, line),
                returnedByLine?.GetValueOrDefault(line.Id) ?? 0m,
                Math.Min(Math.Max(0m, line.CancelledQuantity), Math.Max(0m, line.OrderedQuantity)))).ToList();
            var (saleReturnScope, saleReturnNote) = WorkspaceSaleReturn(candidate, workspaceLines);
            var primaryImage = workspaceLines.Select(line => line.ImageUrl).FirstOrDefault(url => !string.IsNullOrWhiteSpace(url));
            var deliveryState = candidate.Invoice is null ? null : deliveryStates
                .Where(state => state.InvoiceId == candidate.Invoice.Id && state.PackageId == candidate.Package.Id).OrderByDescending(state => state.UpdatedAt).FirstOrDefault();
            var deliveryAttempt = candidate.Invoice is null ? null : deliveryAttempts
                .Where(attempt => attempt.InvoiceId == candidate.Invoice.Id && attempt.PackageId == candidate.Package.Id).OrderByDescending(attempt => attempt.AttemptNumber).FirstOrDefault();
            var manualDocument = manualInvoiceDocuments.FirstOrDefault(document => document.OrderId == candidate.Order.Id);
            var manualDeliveryState = manualDocument is null ? null : manualInvoiceDeliveryStates
                .Where(state => state.DocumentId == manualDocument.Id && state.PackageId == candidate.Package.Id)
                .OrderByDescending(state => state.UpdatedAt).FirstOrDefault();
            var issue = invoiceReadIssues.GetValueOrDefault($"trendyol-invoice-package-read:{candidate.Package.ConnectionId}:{candidate.Package.Id}");
            if (issue == default
                && orderSnapshotsForItem is not null
                && !string.IsNullOrWhiteSpace(orderSnapshotsForItem.ExternalOrderId))
                invoiceReadIssues.TryGetValue($"order-invoice-reconciliation:{orderSnapshotsForItem.ConnectionId}:{orderSnapshotsForItem.ExternalOrderId}", out issue);
            var hasReadIssue = issue != default;
            var shouldDisplayReadIssue = hasReadIssue && InvoiceWorkspaceReadIssuePolicy.ShouldDisplay(issue.Code);
            if (!shouldDisplayReadIssue) issue = default;
            var hasFiscalDocument = candidate.Invoice is not null && invoiceDocumentIds.Contains(candidate.Invoice.Id);
            var deliveryStatus = manualDeliveryState?.Status
                ?? InvoiceDeliveryRecoveryPolicy.DisplayDeliveryStatus(deliveryState?.Status, deliveryState?.ExternalIdempotencyKey)
                ?? deliveryAttempt?.Status
                ?? (candidate.Package.MarketplaceInvoiceStatus == MarketplaceInvoiceStatus.Invoiced ? "REMOTE_PRESENT_UNMATCHED" : "NOT_SENT");
            var currentPlatformInvoiceUrl = packageDetailsForItem?.MarketplaceInvoiceUrl ?? candidate.Package.MarketplaceInvoiceUrl;
            // Hepsiburada does not return the invoice link, but once our own delivery is confirmed the platform holds exactly the link we sent.
            // A delivery since 17 Nov 2026 recorded its own link; an older one sent the invoice's latest document link.
            if (string.IsNullOrWhiteSpace(currentPlatformInvoiceUrl) && candidate.Invoice is not null && deliveryState?.Status == "CONFIRMED")
                currentPlatformInvoiceUrl = deliveryState.InvoiceLink
                    ?? (deliveredLinks.TryGetValue(candidate.Invoice.Id, out var deliveredLink) ? deliveredLink : null);
            var allowedActions = InvoiceWorkspaceActionPolicy.Resolve(
                candidate.Connection.PlatformCode,
                candidate.Package.MarketplaceInvoiceStatus,
                candidate.Invoice is not null,
                candidate.Invoice?.Status,
                hasFiscalDocument,
                manualDocument is not null,
                candidate.CanCreateInvoice,
                hasReadIssue);
            return new InvoiceWorkspaceItemView(
                candidate.Order.Id,
                candidate.Package.Id,
                orderSnapshotsForItem?.OrderNumber ?? candidate.Order.OrderNumber,
                customerName,
                orderSnapshotsForItem?.OrderedAt ?? candidate.Order.OrderedAt,
                candidate.Package.Status.ToString().ToUpperInvariant(),
                candidate.DeliveredAt,
                candidate.InvoiceDueAt,
                candidate.IsDueSoon,
                orderSnapshotsForItem?.Currency ?? string.Empty,
                KeptAmount(packageDetailsForItem is null
                    ? candidate.Amount
                    : packageDetailsForItem.NetAmount > 0 ? packageDetailsForItem.NetAmount : orderSnapshotsForItem?.NetAmount ?? candidate.Amount,
                    keptShares.TryGetValue(candidate.Order.Id, out var share) ? saleReturnScope == "PARTIAL" ? share.WithReturns : share.WithoutCancelled : null),
                orderLines.Count,
                primaryImage,
                candidate.Package.CargoProviderExternalId,
                packageDetailsForItem?.CargoTrackingNumber ?? candidate.Package.CargoTrackingNumber,
                candidate.Invoice?.Id,
                candidate.InvoiceStatus,
                ResolveInvoiceNumber(candidate.Invoice?.InvoiceNumber, packageDetailsForItem?.MarketplaceInvoiceNumber ?? candidate.Package.MarketplaceInvoiceNumber),
                candidate.CanCreateInvoice,
                orderSnapshotsForItem?.ShipmentAddressSnapshotJson ?? candidate.Order.ShipmentAddressSnapshotJson,
                orderSnapshotsForItem?.InvoiceAddressSnapshotJson ?? candidate.Order.InvoiceAddressSnapshotJson,
                workspaceLines,
                candidate.Invoice?.LastErrorCode,
                deliveryStatus,
                deliveryState?.ExternalReference ?? deliveryAttempt?.ExternalReference,
                hasFiscalDocument,
                candidate.Connection.PlatformCode,
                candidate.Connection.DisplayName,
                candidate.InvoiceCreationEnabled,
                issue == default ? null : issue.Code,
                issue == default ? null : issue.Summary,
                candidate.Connection.Environment,
                currentPlatformInvoiceUrl,
                manualDocument?.Id,
                manualDocument?.DocumentType,
                manualDocument?.DocumentUrl,
                manualDocument?.InvoiceNumber,
                manualDocument?.IssuedAt,
                manualDeliveryState?.Status,
                manualDeliveryState?.ErrorCode,
                candidate.Invoice?.Status.ToString().ToUpperInvariant() ?? (manualDocument is null ? "NONE" : "MANUAL_DOCUMENT"),
                candidate.Package.MarketplaceInvoiceStatus.ToString().ToUpperInvariant(),
                deliveryStatus,
                currentPlatformInvoiceUrl,
                candidate.Package.MarketplaceInvoiceObservedAt,
                allowedActions,
                previousPlatformReferencesByPackage.GetValueOrDefault(candidate.Package.Id) ?? [],
                orderSnapshotsForItem?.ConnectionId,
                orderSnapshotsForItem?.ExternalOrderId,
                packageDetailsForItem?.ExternalPackageId ?? candidate.Package.ExternalPackageId,
                candidate.Invoice is null ? null : deliveryRetries.GetValueOrDefault(candidate.Invoice.Id)?.View,
                candidate.Invoice is null ? null : returnDocumentNotes.GetValueOrDefault(candidate.Invoice.Id),
                InvoiceLabelPolicy.HandSetInvoiceStatus(candidate.Package.ManualInvoiceStatus),
                saleReturnScope,
                saleReturnNote,
                !candidate.NeedsNoInvoice && WorkspaceProblem(candidate) is { } problem ? InvoiceProblemNoticePolicy.StateCode(problem) : null,
                WorkspaceReviewReason(candidate),
                IsReviewMarked(candidate) && candidate.Mark is { } mark ? new InvoiceReviewMarkView(mark.PackageId, mark.ReasonKey, mark.Note, mark.MarkedByName, mark.MarkedAt) : null,
                WorkspaceReviewKey(candidate),
                InvoiceReviewReasonTexts.Help(WorkspaceReviewReason(candidate), candidate.Invoice?.Status, candidate.Invoice?.LastErrorCode, candidate.Invoice?.ExternalReference,
                    canResend: !string.Equals(candidate.Connection.PlatformCode, "SHOPIFY", StringComparison.OrdinalIgnoreCase) && candidate.Invoice is not null
                        && deliveryRetries.GetValueOrDefault(candidate.Invoice.Id)?.View is { State: not "IN_PROGRESS" }),
                InvoiceNoInvoiceDuePolicy.Wire(candidate.NoInvoiceDue),
                candidate.OrderClass.ReturnChip,
                candidate.OrderClass.MovedToReturns,
                candidate.Invoice is null && !HasMarketplaceInvoiceObservation(candidate) && keptShares.TryGetValue(candidate.Order.Id, out var check)
                    && (saleReturnScope == "PARTIAL" ? check.ReturnUnverifiable : check.CancelUnverifiable)
                    ? InvoiceSaleReturnPolicy.DiscountNotAllocatableCode : null,
                InvoiceType: candidate.Invoice?.InvoiceType);
        }).ToList();
    }

    // The share of a partly returned order's amount its kept units make (owner's rule of 6 Nov 2026): the kept-units
    // total the sale invoice would carry (InvoiceSaleReturnPolicy.KeptTotals) over the order total. A package row shows
    // its amount times this share, so a one-package order shows exactly the invoice total. Only partly returned orders
    // are in the result.
    // The share of the order's amount a row shows (owner, 1 Dec 2026: cancelled units are left out of the total; owner,
    // 6 Nov 2026: so are the returned units of an order not invoiced yet). WithoutCancelled: without the cancelled units;
    // WithReturns: without the returned units too. A fully cancelled order keeps its amount (what was sold).
    private async Task<IReadOnlyDictionary<Guid, (decimal WithoutCancelled, decimal WithReturns, bool CancelUnverifiable, bool ReturnUnverifiable)>> KeptAmountSharesAsync(Guid tenantId, IReadOnlyList<WorkspaceCandidate> candidates, IReadOnlyList<OrderLine> lines, CancellationToken cancellationToken)
    {
        var cancelledLineOrders = lines.Where(line => line.CancelledQuantity > 0).Select(line => line.OrderId).ToHashSet();
        var partial = candidates.Where(candidate => !candidate.OrderClass.OrderCancelled
                && (candidate.ReturnState?.Scope == InvoiceSaleReturnScope.Partial || cancelledLineOrders.Contains(candidate.Order.Id)))
            .Select(candidate => candidate.Order.Id).Distinct().ToArray();
        if (partial.Length == 0) return new Dictionary<Guid, (decimal, decimal, bool, bool)>();
        var orders = await db.Orders.AsNoTracking().Where(order => order.TenantId == tenantId && partial.Contains(order.Id))
            .Select(order => new { order.Id, order.NetAmount, order.GrossAmount, order.DiscountAmount }).ToListAsync(cancellationToken);
        var packages = await MarketplaceSalesService.CurrentShipmentPackages(db)
            .Where(package => package.TenantId == tenantId && partial.Contains(package.OrderId) && package.Status != ShipmentPackageStatus.Cancelled)
            .Select(package => new { package.OrderId, package.NetAmount, package.GrossAmount, package.DiscountAmount }).ToListAsync(cancellationToken);
        var returnStates = candidates.Where(candidate => candidate.ReturnState is not null)
            .GroupBy(candidate => candidate.Order.Id).ToDictionary(group => group.Key, group => group.First().ReturnState!);
        var shares = new Dictionary<Guid, (decimal, decimal, bool, bool)>();
        foreach (var order in orders)
        {
            var totals = InvoiceAmounts.ResolveOrderTotals(order.NetAmount, order.GrossAmount, order.DiscountAmount,
                packages.Where(package => package.OrderId == order.Id).Select(package => new InvoicePackageTotalSource(package.NetAmount, package.GrossAmount, package.DiscountAmount)).ToArray());
            if (totals.PayableAmount <= 0) continue;
            var orderLines = lines.Where(line => line.OrderId == order.Id).ToList();
            var withoutCancelled = InvoiceSaleReturns.WithoutCancelled(orderLines, totals);
            var units = InvoiceSaleReturns.Units(orderLines, returnStates.GetValueOrDefault(order.Id)?.ReturnedByLine ?? new Dictionary<Guid, decimal>());
            var withReturns = InvoiceSaleReturnPolicy.KeptTotals(units, withoutCancelled);
            // The same refusal the preview, the draft and the last check give (INVOICE_DISCOUNT_NOT_ALLOCATABLE), shown on the
            // row before anyone tries (review 1 Dec 2026); nothing is created for it.
            var cancelUnverifiable = InvoiceSaleReturns.CancelledAmbiguous(orderLines, totals);
            shares[order.Id] = (withoutCancelled.PayableAmount / totals.PayableAmount, withReturns.PayableAmount / totals.PayableAmount,
                cancelUnverifiable, cancelUnverifiable || InvoiceSaleReturnPolicy.IsAmbiguous(units, withoutCancelled));
        }
        return shares;
    }

    internal static decimal KeptAmount(decimal amount, decimal? keptShare) =>
        keptShare is { } share and >= 0 and < 1 ? MoneyRounding.Round(amount * share) : amount;

    // What the returns mean for an order no invoice was issued for yet (owner's rule of 6 Nov 2026): every unit back,
    // no sale invoice; some back, the invoice leaves them out. An issued invoice, or one the marketplace already holds,
    // is not touched by it (its returns get the "İade Belgesi Gerekli" note instead).
    private static (string? Scope, string? Note) WorkspaceSaleReturn(WorkspaceCandidate candidate, IReadOnlyList<InvoiceWorkspaceLineView> lines)
    {
        if (candidate.ReturnState is not { } state || state.Scope == InvoiceSaleReturnScope.None) return (null, null);
        var issued = candidate.Invoice is { } invoice && (!string.IsNullOrWhiteSpace(invoice.ExternalReference) || !string.IsNullOrWhiteSpace(invoice.InvoiceNumber));
        if (issued || HasMarketplaceInvoiceObservation(candidate)) return (null, null);
        if (state.Scope == InvoiceSaleReturnScope.Full) return ("FULL", InvoiceSaleReturnPolicy.FullyReturnedMessage);
        var returned = lines.Where(line => line.ReturnedQuantity > 0)
            .Select(line => string.Create(CultureInfo.GetCultureInfo("tr-TR"), $"{line.Description} ({line.ReturnedQuantity:0.##} adet)"))
            .ToList();
        return ("PARTIAL", $"İade edilen ürünler faturaya girmez: {string.Join(", ", returned)}.");
    }

    private static InvoiceWorkspacePageView EmptyWorkspacePage(int pageNumber, int pageSize) =>
        new([], 0, pageNumber, pageSize, 1, 0, 0, 0, 0, 0, false, [], [], []);

    // The status filter's value of a row, in the order the web list shows it (invoice-workspace-status.ts, scan F-11,
    // 13 Nov 2026): an invoice that needs correcting, then a failure that cannot simply be issued again, come before
    // the marketplace's own "invoiced", so such a row is not filed under "Faturası Mevcut".
    internal const string SelfRetriedSubmissionLabel = "FATURA_YENIDEN_DENENECEK";

    internal static bool IsAcceptedInTransit(string label, InvoiceStatus? status, string? lastErrorCode) =>
        label == "FATURA_PLATFORMA_AKTARILMADI" && status == InvoiceStatus.Accepted && string.IsNullOrWhiteSpace(lastErrorCode);

    internal const string ReviewRequiredDisplayLabel = "FATURA_INCELEME_GEREKIYOR";

    // What a refused/review label shows for a problem state that is not a refusal (display only; actions read the label).
    internal static string? ProblemDisplayLabel(InvoiceProblemNoticePolicy.State? problem) => problem switch
    {
        InvoiceProblemNoticePolicy.State.ResultUnknown => "FATURA_BELIRSIZ",
        InvoiceProblemNoticePolicy.State.ReviewRequired => ReviewRequiredDisplayLabel,
        InvoiceProblemNoticePolicy.State.DeliveryFailed or InvoiceProblemNoticePolicy.State.RetriesStopped => "FATURA_PLATFORMA_AKTARILMADI",
        _ => null
    };

    private static string WorkspaceInvoiceDisplayStatus(WorkspaceCandidate candidate)
    {
        if (candidate.InvoiceStatus == AdjustmentRequiredLabel) return candidate.InvoiceStatus;
        // Display only (review 29 Nov 2026): an accepted invoice with no error is on its way, not "İletilemedi"; its label
        // (and so every action the row offers) stays as it was.
        if (IsAcceptedInTransit(candidate.InvoiceStatus, candidate.Invoice?.Status, candidate.Invoice?.LastErrorCode)) return "FATURA_ISLENIYOR";
        // Display only, as the web row (invoice-workspace-status.ts): a "refused" row whose outcome is unknown reads as its
        // notice does, and a submission a job retries by itself (sign-in, rate limit) is not "Oluşturulamadı".
        // Review 29 Nov 2026: a refused/review label never contradicts the problem state (an issued invoice in review is not
        // "Oluşturulamadı"; invoice-workspace-status.ts problemDisplayStatus is the same table).
        if (candidate.InvoiceStatus is "FATURA_REDDEDILDI" or "MANUAL_REVIEW" or "REJECTED" or "VALIDATION_FAILED" && candidate.Invoice is { } refused)
        {
            var problem = WorkspaceProblem(candidate);
            if (ProblemDisplayLabel(problem) is { } shown) return shown;
            if (candidate.InvoiceStatus == "FATURA_REDDEDILDI" && refused.Status == InvoiceStatus.Submitting && problem is null) return SelfRetriedSubmissionLabel;
        }
        if (!candidate.CanCreateInvoice && candidate.InvoiceStatus is "FATURA_REDDEDILDI" or "FATURA_PLATFORMA_AKTARILMADI" or "REJECTED" or "VALIDATION_FAILED" or "MANUAL_REVIEW" or "MARKETPLACE_FAILED")
            return candidate.InvoiceStatus;
        if (HasMarketplaceInvoiceObservation(candidate)) return "FATURA_KONTROLDE";
        if (candidate.InvoiceStatus == InvoiceLabelPolicy.ShopifyUnconfirmedInvoiceLabel) return candidate.InvoiceStatus;
        if (candidate.CanCreateInvoice || candidate.InvoiceStatus == "FATURA_BEKLIYOR") return "FATURA_BEKLIYOR";
        if (candidate.InvoiceStatus is "FATURA_REDDEDILDI" or "FATURA_BELIRSIZ" or "REJECTED" or "VALIDATION_FAILED" or "MANUAL_REVIEW" or "MARKETPLACE_FAILED") return candidate.InvoiceStatus;
        if (candidate.InvoiceStatus is "FATURA_YUKLENDI" or "FATURA_KESILDI" or "COMPLETED") return "FATURA_KONTROLDE";
        if (candidate.InvoiceStatus == "FATURA_PLATFORMA_BEKLIYOR") return "FATURA_ISLENIYOR";
        return string.IsNullOrWhiteSpace(candidate.InvoiceStatus) ? "FATURA_BILINMIYOR" : candidate.InvoiceStatus;
    }

    private static string WorkspaceInvoiceStatus(
        WorkspacePackageProjection package,
        WorkspaceOrderProjection order,
        WorkspaceInvoiceProjection? invoice,
        WorkspaceConnectionProjection connection)
    {
        // An order that needs no sale invoice (every unit cancelled or returned, nothing issued) takes its own label before
        // this one is read (InvoiceNoInvoiceDuePolicy.Label, WorkspaceNoInvoiceDue).
        if (InvoiceLabelPolicy.ManualInvoiceLabel(package.ManualInvoiceStatus) is { } manual) return manual;

        if (invoice is null)
        {
            switch (package.MarketplaceInvoiceStatus)
            {
                case MarketplaceInvoiceStatus.Invoiced: return "FATURA_KONTROLDE";
                case MarketplaceInvoiceStatus.Received: return "FATURA_KONTROLDE";
                case MarketplaceInvoiceStatus.Rejected: return "FATURA_REDDEDILDI";
                case MarketplaceInvoiceStatus.NotInvoiced:
                    return string.Equals(connection.PlatformCode, "SHOPIFY", StringComparison.OrdinalIgnoreCase)
                        ? InvoiceLabelPolicy.ShopifyUnconfirmedInvoiceLabel
                        : "FATURA_BEKLIYOR";
            }
            return InvoiceLabelPolicy.InvoiceLabelForPlatform(
                null,
                null,
                package.MarketplaceInvoiceStatus,
                order.CustomerSnapshotJson,
                [package.RawStatus],
                connection.PlatformCode,
                invoice?.HasConfirmedMarketplaceDelivery == true);
        }

        if (invoice.Status is InvoiceStatus.Accepted or InvoiceStatus.MarketplacePending or InvoiceStatus.MarketplaceFailed or InvoiceStatus.Submitted
            || invoice.Status == InvoiceStatus.ManualReview && !string.IsNullOrWhiteSpace(invoice.InvoiceNumber))
        {
            if (invoice.HasConfirmedMarketplaceDelivery) return "FATURA_KONTROLDE";
            // The invoice exists at the provider. It is a delivery problem once the platform leg failed, needs review, or
            // stopped with an error while waiting; until then it is simply on its way.
            var deliveryProblem = invoice.Status is InvoiceStatus.MarketplaceFailed or InvoiceStatus.ManualReview
                || invoice.Status == InvoiceStatus.MarketplacePending && !string.IsNullOrWhiteSpace(invoice.LastErrorCode)
                || InvoiceMarketplaceRetryPolicy.IsDeliveryReview(invoice.Status, invoice.LastErrorCode)
                || InvoiceMarketplaceRetryPolicy.CanRetryDelivery(invoice.Status, invoice.LastErrorCode);
            return deliveryProblem ? "FATURA_PLATFORMA_AKTARILMADI" : "FATURA_ISLENIYOR";
        }
        if (SharedFiscalLabel(invoice.Status, invoice.LastErrorCode, invoice.ExternalReference) is { } shared)
            return shared;
        if (invoice.Status == InvoiceStatus.Completed)
            return "FATURA_KONTROLDE";

        return InvoiceLabelPolicy.InvoiceLabelForPlatform(
            invoice?.Status,
            invoice?.InvoiceNumber,
            package.MarketplaceInvoiceStatus,
            order.CustomerSnapshotJson,
            [package.RawStatus],
            connection.PlatformCode,
            invoice?.HasConfirmedMarketplaceDelivery == true);
    }

    internal const string AdjustmentRequiredLabel = "FATURA_DUZELTME_GEREKLI";

    // The fiscal states the orders page and the invoice workspace label alike (MarketplaceSalesService uses this too):
    // a submission refused before the provider created anything, a lost answer, a submission in flight, and an issued
    // invoice whose order was cancelled or returned (AdjustmentRequired: e-Archive cancellation or a return invoice is
    // due). Null for every other state; each page adds its own view of the marketplace delivery.
    internal static string? SharedFiscalLabel(InvoiceStatus status, string? lastErrorCode, string? externalReference) => status switch
    {
        InvoiceStatus.Submitting or InvoiceStatus.UnknownResult => FiscalSubmissionLabel(status, lastErrorCode, externalReference),
        InvoiceStatus.AdjustmentRequired => AdjustmentRequiredLabel,
        _ => null
    };

    // A submission the provider refused before creating anything is an error the operator can retry, not
    // work in progress; a submission whose answer was lost is uncertain, not rejected.
    internal static string FiscalSubmissionLabel(InvoiceStatus status, string? lastErrorCode, string? externalReference) => status switch
    {
        InvoiceStatus.UnknownResult => "FATURA_BELIRSIZ",
        InvoiceStatus.Submitting when IsStoppedBeforeProvider(status, lastErrorCode, externalReference) => "FATURA_REDDEDILDI",
        _ => "FATURA_ISLENIYOR"
    };

    private static bool WorkspaceMatchesInvoiceAction(WorkspaceCandidate candidate, string? filter, bool providerHasCredential)
    {
        if (string.IsNullOrWhiteSpace(filter) || filter.Equals("ALL", StringComparison.OrdinalIgnoreCase)) return true;
        var retryable = candidate.InvoiceStatus is "FATURA_REDDEDILDI" or "FATURA_PLATFORMA_AKTARILMADI" or "REJECTED" or "VALIDATION_FAILED" or "MANUAL_REVIEW" or "MARKETPLACE_FAILED";
        var available = candidate.InvoiceCreationEnabled
            && (candidate.Connection.PlatformCode == "SHOPIFY"
                ? candidate.CanCreateInvoice
                : providerHasCredential && (candidate.Invoice is null ? candidate.CanCreateInvoice : retryable));
        return filter.Equals("CREATABLE", StringComparison.OrdinalIgnoreCase) ? available
            : filter.Equals("NOT_CREATABLE", StringComparison.OrdinalIgnoreCase) && !available;
    }

    private sealed record WorkspacePackageProjection(
        Guid Id, string ExternalPackageId, Guid OrderId, Guid ConnectionId, string? CargoProviderExternalId, string? CargoTrackingNumber,
        ShipmentPackageStatus Status, string RawStatus, DateTimeOffset StatusOccurredAt,
        MarketplaceInvoiceStatus MarketplaceInvoiceStatus, string? MarketplaceInvoiceNumber, string? MarketplaceInvoiceUrl,
        DateTimeOffset? MarketplaceInvoiceObservedAt, string? ManualInvoiceStatus);
    private sealed record WorkspaceOrderProjection(
        Guid Id, string OrderNumber, string? DerivedStatus, DateTimeOffset OrderedAt,
        string CustomerSnapshotJson, string ShipmentAddressSnapshotJson, string InvoiceAddressSnapshotJson);
    private sealed record WorkspaceConnectionProjection(Guid Id, string PlatformCode, string DisplayName, bool InvoiceCreationEnabled, string Environment);
    private sealed record WorkspaceInvoiceProjection(Guid Id, Guid OrderId, Guid? PackageId, InvoiceStatus Status, string? InvoiceNumber, string? LastErrorCode, string? ExternalReference, DateTimeOffset CreatedAt, string? CurrentDeliveryStateStatus, bool HasConfirmedHistoricalAttempt, int DeliveryRetryAttempts = 0, DateTimeOffset? DeliveryRetryNextAt = null, string? InvoiceType = null)
    {
        public bool HasConfirmedMarketplaceDelivery => MarketplaceInvoiceDeliveryEvidencePolicy.HasConfirmedDelivery(CurrentDeliveryStateStatus, HasConfirmedHistoricalAttempt);
    }
    private sealed record WorkspaceCandidateSource(WorkspacePackageProjection Package, WorkspaceOrderProjection Order);
    private sealed record WorkspaceScanCursor(DateTimeOffset StatusOccurredAt, Guid PackageId);
    private sealed record WorkspaceCandidate(
        WorkspacePackageProjection Package, WorkspaceOrderProjection Order, WorkspaceConnectionProjection Connection,
        WorkspaceInvoiceProjection? Invoice, string InvoiceStatus, bool CanCreateInvoice, bool IsDueSoon, DateTimeOffset? DeliveredAt,
        DateTimeOffset? InvoiceDueAt, decimal Amount, string CustomerName, bool InvoiceCreationEnabled, InvoiceSaleReturnState? ReturnState = null,
        InvoiceReviewMark? Mark = null, ReturnDocumentNote? ReturnDocument = null,
        WorkspaceOrderClass? Class = null, bool CancelledRow = false)
    {
        public string? InvoiceNumber => ResolveInvoiceNumber(Invoice?.InvoiceNumber, Package.MarketplaceInvoiceNumber);
        public WorkspaceOrderClass OrderClass => Class ?? WorkspaceOrderClass.None;
        public NoInvoiceDueKind NoInvoiceDue => OrderClass.NoInvoiceDue;
        // Every unit cancelled or returned and nothing issued (InvoiceNoInvoiceDuePolicy): never in İncelenecekler.
        public bool NeedsNoInvoice => NoInvoiceDue != NoInvoiceDueKind.None;
        // A cancelled package or order the İptaller scan read: kept (for İptaller only) when its whole order is cancelled.
        public bool OutsideLists => CancelledRow && !OrderClass.OrderCancelled;
    }

    // The order line's photo, found as on the order screens (OrderLineCatalog): the panel's own photo first, it does not
    // expire; else the address the marketplace sent with the line.
    private static string? WorkspaceLineImage(OrderLineCatalog catalog, OrderLine line) =>
        catalog.CatalogImageUrl(catalog.Variant(line)) ?? OrderSnapshotReader.SourceLineImageUrl(line.SourceSnapshotJson);

    internal static string? ResolveInvoiceNumber(string? invoiceNumber, string? marketplaceInvoiceNumber) =>
        !string.IsNullOrWhiteSpace(marketplaceInvoiceNumber) ? marketplaceInvoiceNumber : !string.IsNullOrWhiteSpace(invoiceNumber) ? invoiceNumber : null;

    // The invoice detail is about the fiscal document itself: its own number comes first, so a different
    // number seen on the marketplace is not hidden behind it (the workspace lists the marketplace's).
    internal static string? DetailInvoiceNumber(string? invoiceNumber, string? marketplaceInvoiceNumber) =>
        !string.IsNullOrWhiteSpace(invoiceNumber) ? invoiceNumber : !string.IsNullOrWhiteSpace(marketplaceInvoiceNumber) ? marketplaceInvoiceNumber : null;

    // The issuing deadline of an order-level sale invoice: InvoiceDueDays after the first delivered package
    // (the stricter one); none before anything is delivered.
    internal static DateTimeOffset? InvoiceIssueDueAt(IEnumerable<(ShipmentPackageStatus Status, DateTimeOffset StatusOccurredAt)> activePackages)
    {
        var delivered = activePackages.Where(item => item.Status == ShipmentPackageStatus.Delivered).Select(item => item.StatusOccurredAt).ToArray();
        return delivered.Length == 0 ? null : delivered.Min().AddDays(DashboardMetricPolicy.InvoiceDueDays);
    }

    internal static string InvoiceWorkspaceCustomerName(string customerJson, string invoiceAddressJson, string shipmentAddressJson = "{}")
    {
        static string? Find(JsonElement element, params string[] names)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                {
                    if (names.Contains(property.Name, StringComparer.OrdinalIgnoreCase) && property.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.Array or JsonValueKind.Object))
                    {
                        var text = property.Value.ToString(); if (!string.IsNullOrWhiteSpace(text)) return text;
                    }
                    var nested = Find(property.Value, names); if (!string.IsNullOrWhiteSpace(nested)) return nested;
                }
            }
            else if (element.ValueKind == JsonValueKind.Array) foreach (var item in element.EnumerateArray()) { var nested = Find(item, names); if (!string.IsNullOrWhiteSpace(nested)) return nested; }
            return null;
        }
        static JsonDocument ParseOrEmpty(string json)
        {
            try { return JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json); }
            catch (JsonException) { return JsonDocument.Parse("{}"); }
        }
        static string? AddressName(JsonElement address)
        {
            var first = Find(address, "recipientFirstName", "customerFirstName", "firstName");
            var last = Find(address, "recipientLastName", "customerLastName", "lastName");
            var full = string.Join(' ', new[] { first, last }.Where(x => !string.IsNullOrWhiteSpace(x)));
            return !string.IsNullOrWhiteSpace(full)
                ? full
                : Find(address, "fullName", "recipientName", "customerName", "buyerName", "name", "company", "companyName");
        }
        using var customer = ParseOrEmpty(customerJson);
        var first = Find(customer.RootElement, "customerFirstName", "firstName");
        var last = Find(customer.RootElement, "customerLastName", "lastName");
        var full = string.Join(' ', new[] { first, last }.Where(x => !string.IsNullOrWhiteSpace(x)));
        if (!string.IsNullOrWhiteSpace(full)) return full;
        var customerName = Find(customer.RootElement, "fullName", "name", "customerName", "recipientName", "buyerName");
        if (!string.IsNullOrWhiteSpace(customerName)) return customerName;
        using var invoiceAddress = ParseOrEmpty(invoiceAddressJson);
        var invoiceName = AddressName(invoiceAddress.RootElement);
        if (!string.IsNullOrWhiteSpace(invoiceName)) return invoiceName;
        using var shipmentAddress = ParseOrEmpty(shipmentAddressJson);
        return AddressName(shipmentAddress.RootElement) ?? "—";
    }

    private const string SaleInvoiceStatusBlockedMessage = "Teslim edilememiş veya ödemesi beklenen sipariş/paket için satış faturası oluşturulmaz. Sipariş durumunu pazaryerinde kontrol edin.";

    public async Task<ServiceResult<InvoiceDetailView>> CreateDraftAsync(Guid tenantId, CreateInvoiceCommand command, string idempotencyKey, CancellationToken cancellationToken)
    {
        // An adjustment would still be sent as a full SATIS e-Archive outside the order's one-invoice guard,
        // so a second fiscal invoice for the same goods could reach the tax authority. Refused until a real
        // IADE flow (IADE type, original number/date, accepted original) exists.
        if (command.OriginalInvoiceId is not null)
            return Refuse<InvoiceDetailView>(InvoiceIssuePolicy.AdjustmentFlowUnavailable);
        var existing = await db.Invoices.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.IdempotencyKey == idempotencyKey, cancellationToken);
        if (existing is not null) return await GetAsync(tenantId, existing.Id, cancellationToken);
        await using var mutationTransaction = command.OriginalInvoiceId is null && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            : null;
        if (command.OriginalInvoiceId is null)
        {
            if (!await InvoiceOrderMutationLock.AcquireAsync(db, tenantId, command.OrderId, cancellationToken))
                return ServiceResult<InvoiceDetailView>.Fail("ORDER_NOT_FOUND", "Sipariş bulunamadı.", 404);
            existing = await db.Invoices.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.IdempotencyKey == idempotencyKey, cancellationToken);
            if (existing is not null)
            {
                if (mutationTransaction is not null) await mutationTransaction.CommitAsync(cancellationToken);
                return await GetAsync(tenantId, existing.Id, cancellationToken);
            }
            if (await db.ManualOrderInvoiceDocuments.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.OrderId == command.OrderId && x.Status == "ACTIVE", cancellationToken))
                return ServiceResult<InvoiceDetailView>.Fail("MANUAL_INVOICE_DOCUMENT_ALREADY_EXISTS", "Bu sipariş için manuel fatura belgesi zaten kayıtlı. İkinci mali fatura oluşturulamaz; mevcut belgeyi platforma iletin.", 409);
            var duplicateCount = await db.Invoices.AsNoTracking().CountAsync(x => x.TenantId == tenantId
                && x.OrderId == command.OrderId && x.OriginalInvoiceId == null && x.SequencePurpose == "SALE", cancellationToken);
            if (duplicateCount > 0)
                return ServiceResult<InvoiceDetailView>.Fail("INVOICE_ALREADY_EXISTS", duplicateCount == 1
                    ? "Bu sipariş için mali satış faturası zaten kayıtlı; ikinci fatura oluşturulamaz."
                    : "Bu siparişte birden fazla eski mali fatura kaydı var. Kayıtlar korunuyor ve yeni kesim inceleme tamamlanana kadar kapalı.", 409);
        }
        var order = await db.Orders.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == command.OrderId, cancellationToken);
        if (order is null) return Invalid<InvoiceDetailView>("orderId", "Sipariş bulunamadı.");
        ShipmentPackage? selectedPackage = null;
        if (command.PackageId is { } packageId)
        {
            selectedPackage = await db.ShipmentPackages.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == packageId && x.OrderId == command.OrderId, cancellationToken);
            if (selectedPackage is null) return Invalid<InvoiceDetailView>("packageId", "Paket siparişe ait değil.");
        }
        // Owner, 1 Dec 2026 evening (InvoiceNoInvoiceDuePolicy): an order whose every line was cancelled (cancelled, no current
        // package left, or every line's quantity cancelled) is drafted only with his "Yine de Kes" on the request, and then
        // for the whole original sale (InvoiceSaleReturns.WholeSaleLines, the order's own totals).
        var wholeSale = command.OriginalInvoiceId is null
            && (!DashboardMetricPolicy.IsInvoiceEligibleOrder(order.DerivedStatus) || await NoInvoiceDueCancelledAsync(tenantId, order.Id, cancellationToken));
        if (wholeSale && !command.AcknowledgeNoInvoiceDue)
            return Refuse<InvoiceDetailView>(InvoiceIssuePolicy.OrderFullyCancelled);
        if (command.OriginalInvoiceId is null && !wholeSale && selectedPackage is not null && !DashboardMetricPolicy.IsInvoiceEligiblePackage(selectedPackage.Status))
            return ServiceResult<InvoiceDetailView>.Fail("INVOICE_PACKAGE_NOT_ELIGIBLE", "İptal edilmiş sipariş/paket için satış faturası oluşturulamaz.", 422);
        // D6: an adjustment of an existing invoice stays possible; a new sale invoice is refused.
        if (command.OriginalInvoiceId is null && !wholeSale
            && (DashboardMetricPolicy.IsSaleInvoiceBlockedOrder(order.DerivedStatus)
                || selectedPackage is not null && DashboardMetricPolicy.IsSaleInvoiceBlockedPackage(selectedPackage.Status)))
            return ServiceResult<InvoiceDetailView>.Fail(DashboardMetricPolicy.SaleInvoiceStatusBlockedCode, SaleInvoiceStatusBlockedMessage, 422);
        var provider = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == command.ProviderConnectionId && x.PlatformCode == "TRENDYOL_EFATURAM", cancellationToken);
        if (provider is null) return Invalid<InvoiceDetailView>("billing", "Aktif fatura bağlantısı bulunamadı.");
        var orderConnection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == order.ConnectionId, cancellationToken);
        if (orderConnection is null) return Invalid<InvoiceDetailView>("billing", "Siparişin pazaryeri bağlantısı bulunamadı.");
        var orderPlatform = orderConnection.PlatformCode;
        // D5: a package superseded by a resent or split one is history, not a live package; the same current-package
        // rule as the order screens and the dashboard keeps it out of the invoice totals and allocations.
        var activePackagesForOrder = await MarketplaceSalesService.CurrentShipmentPackages(db)
            .Where(x => x.TenantId == tenantId && x.OrderId == order.Id && (wholeSale || x.Status != ShipmentPackageStatus.Cancelled))
            .ToListAsync(cancellationToken);
        if (command.OriginalInvoiceId is null && !wholeSale && activePackagesForOrder.Any(item => DashboardMetricPolicy.IsSaleInvoiceBlockedPackage(item.Status)))
            return ServiceResult<InvoiceDetailView>.Fail(DashboardMetricPolicy.SaleInvoiceStatusBlockedCode, SaleInvoiceStatusBlockedMessage, 422);
        // A package with a product line that could not be read: its lines and amounts are incomplete, so no sale invoice.
        if (command.OriginalInvoiceId is null && activePackagesForOrder.Any(item => item.UnreadableLineCount > 0))
            return Refuse<InvoiceDetailView>(InvoiceIssuePolicy.OrderLineUnreadableFor(orderPlatform));
        var recipient = await EInvoiceRecipientResolver.ResolveAsync(invoiceProvider,
            new AdapterContext(tenantId, provider.Id, "invoice-draft", $"invoice-draft:{order.Id:N}", timeProvider.GetUtcNow().AddMinutes(1)),
            orderPlatform, order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson, fresh: false, cancellationToken);
        var invoiceType = recipient.InvoiceType;
        if (InvoiceIssuePolicy.Refusal(invoiceType, order.Currency, MicroExportRule.Classify(orderPlatform, order.StoreFrontCode, order.CustomerSnapshotJson), recipient) is { } refusal)
            return Refuse<InvoiceDetailView>(refusal);
        if (command.OriginalInvoiceId is null && invoiceType == "EARSIVFATURA")
        {
            if (!IsValidFiscalDeliveryPackage(selectedPackage is null ? null : new(
                    selectedPackage.ExternalPackageId,
                    selectedPackage.CargoProviderExternalId,
                    selectedPackage.StatusOccurredAt)))
                return ServiceResult<InvoiceDetailView>.Fail("INVOICE_DELIVERY_PACKAGE_REQUIRED", "E-Arşiv için gönderim tarihi ve E-Faturam kataloğunda doğrulanmış kargo firması gerekli. Sipariş paketini yeniden eşitleyin.", 422);
        }
        if (command.OriginalInvoiceId is null && activePackagesForOrder.Any(item => item.ConnectionId != order.ConnectionId))
            return ServiceResult<InvoiceDetailView>.Fail("INVOICE_PACKAGE_CONNECTION_MISMATCH", "Sipariş paketleri farklı pazaryeri bağlantılarına bağlı; yeni mali fatura kesilmedi.", 409);
        // A package the seller reopened after a cancelled invoice (n11, Pazarama, PTT AVM) holds no invoice any more.
        var reopenedPackageIds = await MarketplaceInvoiceReopen.ReopenedPackageIdsAsync(db, tenantId, activePackagesForOrder.Select(item => item.Id).ToArray(), cancellationToken);
        if (command.OriginalInvoiceId is null && activePackagesForOrder.Any(item => item.MarketplaceInvoiceStatus is MarketplaceInvoiceStatus.Invoiced or MarketplaceInvoiceStatus.Received
                && !MarketplaceInvoiceReopen.Overrides(item, reopenedPackageIds)))
            return ServiceResult<InvoiceDetailView>.Fail("MARKETPLACE_INVOICE_ALREADY_PRESENT", "Pazaryerinde fatura bulundu veya işleniyor. Yeni mali fatura kesimi kapatıldı.", 409);
        // A hand-set "Faturası yüklendi" is the seller's word that the marketplace already holds an invoice (Pazarama,
        // n11 and PTT AVM cannot show a seller-panel upload): no second fiscal invoice, whichever the platform.
        if (command.OriginalInvoiceId is null && activePackagesForOrder.Any(item => MarketplaceInvoiceStatePolicy.IsManuallyUploaded(item.ManualInvoiceStatus)))
            return ServiceResult<InvoiceDetailView>.Fail("MARKETPLACE_INVOICE_ALREADY_PRESENT", "Sipariş fatura yüklendi olarak işaretlenmiş. Yeni mali fatura kesimi kapatıldı; önce fatura durumunu değiştirin.", 409);
        if (ActiveIntegrationScope.IsMarketplace(orderPlatform) && !MarketplaceInvoiceCreationPolicy.IsEnabled(orderPlatform, orderConnection.SettingsJson))
            return ServiceResult<InvoiceDetailView>.Fail(MarketplaceInvoiceCreationPolicy.DisabledErrorCode, MarketplaceInvoiceCreationPolicy.DisabledMessage, 422);
        var profile = await ProviderManagedProfile(tenantId, provider.Id, cancellationToken);
        var policy = await ManualPackagePolicy(tenantId, provider.Id, cancellationToken);
        if (command.OriginalInvoiceId is { } originalId && !await db.Invoices.AnyAsync(x => x.TenantId == tenantId && x.Id == originalId, cancellationToken)) return Invalid<InvoiceDetailView>("originalInvoiceId", "Orijinal fatura bulunamadı.");

        var orderLines = await db.OrderLines.AsNoTracking().Where(x => x.TenantId == tenantId && x.OrderId == order.Id).OrderBy(x => x.Id).ToListAsync(cancellationToken);
        if (orderLines.Count == 0) return Invalid<InvoiceDetailView>("orderId", "Fatura taslağı için sipariş satırı gerekir.");
        Dictionary<Guid, decimal>? packageQuantities = null;
        if (command.OriginalInvoiceId is not null && command.PackageId is { } selectedPackageId)
        {
            var activePackageIds = await MarketplaceSalesService.CurrentShipmentPackages(db)
                .Where(x => x.TenantId == tenantId && x.OrderId == order.Id && x.Status != ShipmentPackageStatus.Cancelled)
                .Select(x => x.Id).ToListAsync(cancellationToken);
            var allPackageAllocations = await db.PackageLineAllocations.AsNoTracking()
                .Where(x => x.TenantId == tenantId && activePackageIds.Contains(x.PackageId)).ToListAsync(cancellationToken);
            if (!TryResolvePackageInvoiceLines(orderLines, allPackageAllocations, selectedPackageId, activePackageIds.Count,
                    out orderLines, out packageQuantities, out var allocationError))
                return ServiceResult<InvoiceDetailView>.Fail("INVOICE_PACKAGE_LINE_ALLOCATION_INVALID", allocationError!, 422);
        }
        else if (wholeSale) orderLines = InvoiceSaleReturns.WholeSaleLines(orderLines).ToList();
        else
        {
            var allocations = await db.PackageLineAllocations.AsNoTracking()
                .Where(x => x.TenantId == tenantId && activePackagesForOrder.Select(item => item.Id).Contains(x.PackageId)).ToListAsync(cancellationToken);
            if (!TryResolveWholeOrderInvoiceLines(orderLines, allocations, activePackagesForOrder.Select(item => item.Id).ToArray(), out orderLines, out var allocationError))
                return ServiceResult<InvoiceDetailView>.Fail("INVOICE_PACKAGE_LINE_ALLOCATION_INVALID", allocationError!, 422);
        }
        var allOrderLines = await db.OrderLines.AsNoTracking().Where(x => x.TenantId == tenantId && x.OrderId == order.Id).ToListAsync(cancellationToken);
        // Owner's rule of 6 Nov 2026: returned units never go on a sale invoice. An order whose every unit came back gets
        // none; a partly returned one is invoiced for the units kept (InvoiceSaleReturns).
        // Owner's rule of 1 Dec 2026: such an order is drafted only with his "Yine de Kes" on the request
        // (AcknowledgeNoInvoiceDue), and then for the whole sale; the acknowledgement stays on the invoice.
        IReadOnlyDictionary<Guid, decimal> returnedUnits = new Dictionary<Guid, decimal>();
        var noInvoiceDueAcknowledged = wholeSale;
        if (command.OriginalInvoiceId is null && !wholeSale)
        {
            returnedUnits = await InvoiceSaleReturns.ReturnedUnitsAsync(db, tenantId, order.Id, cancellationToken);
            if (InvoiceSaleReturnPolicy.Classify(InvoiceSaleReturns.Units(orderLines, returnedUnits)) == InvoiceSaleReturnScope.Full)
            {
                if (!command.AcknowledgeNoInvoiceDue) return Refuse<InvoiceDetailView>(InvoiceIssuePolicy.OrderFullyReturned);
                noInvoiceDueAcknowledged = true;
                returnedUnits = new Dictionary<Guid, decimal>();
            }
        }
        var invoicedLines = orderLines.Where(line => line.OrderedQuantity - line.CancelledQuantity - returnedUnits.GetValueOrDefault(line.Id) > 0
            || packageQuantities is not null).ToList();
        // A line the marketplace reported no VAT rate for takes its product card's rate; with neither, nothing is issued.
        var lineVatRates = await InvoiceLineVatRates.ResolveAsync(db, tenantId, orderPlatform, order.ConnectionId, invoicedLines, cancellationToken);
        if (!InvoiceLineVatRates.TryApply(invoicedLines, lineVatRates, out var vatRates))
            return Refuse<InvoiceDetailView>(InvoiceIssuePolicy.LineVatRateUnknownFor(orderPlatform));
        var now = timeProvider.GetUtcNow(); var invoice = new Invoice
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            OrderId = order.Id,
            PackageId = command.OriginalInvoiceId is null ? null : command.PackageId,
            OrderFiscalGuarded = command.OriginalInvoiceId is null,
            ProviderConnectionId = provider.Id,
            LegalEntityProfileId = profile.Id,
            InvoicePolicyId = policy.Id,
            InvoiceType = invoiceType,
            SequencePurpose = command.OriginalInvoiceId is null ? "SALE" : "ADJUSTMENT",
            Currency = order.Currency,
            Note = string.Empty,
            IncludeInternetSalesInfo = command.IncludeInternetSalesInfo,
            DueAt = InvoiceIssueDueAt(activePackagesForOrder.Select(item => (item.Status, item.StatusOccurredAt))),
            IdempotencyKey = idempotencyKey,
            OriginalInvoiceId = command.OriginalInvoiceId,
            Status = InvoiceStatus.Draft,
            NoInvoiceDueAcknowledgedAt = noInvoiceDueAcknowledged ? now : null,
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        };
        var activePackages = activePackagesForOrder;
        var resolvedTotals = InvoiceAmounts.ResolveOrderTotals(
            order.NetAmount,
            order.GrossAmount,
            order.DiscountAmount,
            activePackages.Select(item => new InvoicePackageTotalSource(item.NetAmount, item.GrossAmount, item.DiscountAmount)).ToArray());
        // Owner, 1 Dec 2026: cancelled units are left out of the amount (InvoiceSaleReturns.WithoutCancelled); the whole sale
        // of a cancelled order and an adjustment keep the totals as they are.
        // Never a guessed amount (review 1 Dec 2026): removed units and a discount no line explains refuse the draft.
        if (!wholeSale && command.OriginalInvoiceId is null && InvoiceSaleReturns.CancelledAmbiguous(allOrderLines, resolvedTotals))
            return Refuse<InvoiceDetailView>(InvoiceIssuePolicy.DiscountNotAllocatable);
        var orderTotals = wholeSale || command.OriginalInvoiceId is not null ? resolvedTotals : InvoiceSaleReturns.WithoutCancelled(allOrderLines, resolvedTotals);
        if (command.OriginalInvoiceId is null && InvoiceSaleReturnPolicy.IsAmbiguous(InvoiceSaleReturns.Units(orderLines, returnedUnits), orderTotals))
            return Refuse<InvoiceDetailView>(InvoiceIssuePolicy.DiscountNotAllocatable);
        var remotePayable = orderTotals.PayableAmount;
        var packageGrossAmount = orderTotals.GrossAmount;
        var packageDiscountAmount = orderTotals.DiscountAmount;
        if (command.OriginalInvoiceId is not null && command.PackageId is { } billedPackageId)
        {
            var billedPackage = await db.ShipmentPackages.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == billedPackageId).Select(x => new { x.GrossAmount, x.DiscountAmount, x.NetAmount, x.OrderId }).SingleAsync(cancellationToken);
            if (billedPackage.NetAmount > 0) remotePayable = billedPackage.NetAmount;
            packageGrossAmount = billedPackage.GrossAmount;
            packageDiscountAmount = billedPackage.DiscountAmount;
            // B14A-07 (audit 6 Dec 2026): a "provider is not SHOPIFY" exception stood here and below. The provider is always
            // the E-Faturam connection (read above), so it never applied: an amount that is not positive refuses the draft
            // on every marketplace, Shopify included, and still does. No invoice is ever drafted for zero.
            if (billedPackage.NetAmount <= 0 && await db.ShipmentPackages.AsNoTracking().CountAsync(x => x.TenantId == tenantId && x.OrderId == billedPackage.OrderId, cancellationToken) != 1)
                return Invalid<InvoiceDetailView>("packageId", "Paket toplamı henüz Trendyol'dan doğrulanmadı; siparişi yeniden eşitleyin.");
        }
        else if (remotePayable <= 0)
        {
            return Invalid<InvoiceDetailView>("orderId", "Sipariş toplamı ve paket toplamları doğrulanamadı; mali fatura kesilmeden önce siparişi yeniden eşitleyin.");
        }
        IReadOnlyList<InvoicePackageLineSource> sourceLines;
        if (packageQuantities is null)
        {
            var plan = InvoiceSaleReturns.Plan(orderLines, returnedUnits, line => vatRates[line.Id], new(packageGrossAmount, packageDiscountAmount, remotePayable));
            sourceLines = plan.Lines;
            (packageGrossAmount, packageDiscountAmount, remotePayable) = (plan.Totals.GrossAmount, plan.Totals.DiscountAmount, plan.Totals.PayableAmount);
        }
        else
        {
            sourceLines = orderLines.Select(line => new InvoicePackageLineSource(line.Id, line.TitleSnapshot, line.Sku,
                packageQuantities.GetValueOrDefault(line.Id), line.UnitPrice, vatRates[line.Id])).ToArray();
        }
        if (!InvoiceAmounts.TryCalculatePackage(sourceLines, packageGrossAmount, packageDiscountAmount, remotePayable, out var amounts, out var calculationError))
            return Invalid<InvoiceDetailView>("orderId", calculationError ?? "Fatura kalemleri paket tutarıyla uyuşmuyor.");
        var lines = amounts!.Lines.Select((line, index) => new InvoiceLine
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            InvoiceId = invoice.Id,
            OrderLineId = line.OrderLineId,
            LineSequence = index + 1,
            DescriptionSnapshot = line.Description,
            SkuSnapshot = line.Sku,
            UnitSnapshot = "ADET",
            Quantity = line.Quantity,
            UnitPrice = line.UnitPrice,
            DiscountAmount = line.DiscountAmount,
            VatRate = line.VatRate,
            VatAmount = line.VatAmount,
            LineTotal = line.PayableAmount
        }).ToList();
        invoice.TaxExclusiveTotal = amounts.TaxExclusiveTotal;
        invoice.DiscountTotal = amounts.DiscountTotal;
        invoice.TaxTotal = amounts.TaxTotal;
        invoice.PayableTotal = amounts.PayableTotal;
        invoice.Note = InvoiceAmounts.TurkishInvoiceNote(invoice.PayableTotal);
        db.Invoices.Add(invoice); db.InvoiceLines.AddRange(lines);
        var receiverJson = JsonSerializer.Serialize(new
        {
            order.OrderNumber,
            order.OrderedAt,
            order.CustomerSnapshotJson,
            order.InvoiceAddressSnapshotJson,
            order.ShipmentAddressSnapshotJson,
            FiscalDeliveryPackage = selectedPackage is null ? null : new InvoiceFiscalDeliveryPackageSnapshot(
                selectedPackage.ExternalPackageId,
                selectedPackage.CargoProviderExternalId,
                await FiscalSentAtAsync(db, tenantId, selectedPackage.Id, selectedPackage.StatusOccurredAt, cancellationToken))
        });
        db.InvoicePartySnapshots.Add(Snapshot(invoice, "RECEIVER", receiverJson, now));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is Npgsql.PostgresException postgres
            && postgres.SqlState == Npgsql.PostgresErrorCodes.UniqueViolation
            && postgres.ConstraintName == "IX_invoices_TenantId_OrderId_ActiveSaleFiscal")
        {
            db.ChangeTracker.Clear();
            return ServiceResult<InvoiceDetailView>.Fail("INVOICE_ALREADY_EXISTS",
                "Bu sipariş için eşzamanlı bir mali fatura işlemi oluştu. Kayıt korunuyor; güncel durumu yenileyin ve yeni fatura oluşturmayın.", 409);
        }
        if (mutationTransaction is not null) await mutationTransaction.CommitAsync(cancellationToken);
        return await GetAsync(tenantId, invoice.Id, cancellationToken);
    }

    public async Task<ServiceResult<InvoiceDetailView>> GetAsync(Guid tenantId, Guid id, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id
            && db.Orders.Any(order => order.TenantId == tenantId && order.Id == x.OrderId
                && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == order.ConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")))
            && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == x.ProviderConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")), cancellationToken);
        if (invoice is null) return NotFound<InvoiceDetailView>();
        var orderNumber = await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == invoice.OrderId).Select(x => x.OrderNumber).SingleAsync(cancellationToken);
        var marketplaceInvoiceNumber = await db.ShipmentPackages.AsNoTracking()
            .Where(x => x.TenantId == tenantId && (invoice.PackageId.HasValue ? x.Id == invoice.PackageId.Value : x.OrderId == invoice.OrderId))
            .OrderByDescending(x => x.StatusOccurredAt)
            .Select(x => x.MarketplaceInvoiceNumber)
            .FirstOrDefaultAsync(cancellationToken);
        var lines = await db.InvoiceLines.AsNoTracking().Where(x => x.TenantId == tenantId && x.InvoiceId == id).OrderBy(x => x.LineSequence).Select(x => new InvoiceLineView(x.Id, x.LineSequence, x.DescriptionSnapshot, x.SkuSnapshot, x.UnitSnapshot, x.Quantity, x.UnitPrice, x.DiscountAmount, x.VatRate, x.VatAmount, x.LineTotal)).ToListAsync(cancellationToken);
        var documents = await db.InvoiceDocuments.AsNoTracking().Where(x => x.TenantId == tenantId && x.InvoiceId == id).OrderBy(x => x.CreatedAt).Select(x => new InvoiceDocumentView(x.Id, x.DocumentType, x.Sha256, x.CreatedAt)).ToListAsync(cancellationToken);
        var attempts = await db.InvoiceSubmissionAttempts.AsNoTracking().Where(x => x.TenantId == tenantId && x.InvoiceId == id).OrderBy(x => x.AttemptNumber).Select(x => new InvoiceAttemptView(x.AttemptNumber, x.Outcome, x.ErrorCode, x.StartedAt, x.CompletedAt)).ToListAsync(cancellationToken);
        var deliveries = await db.MarketplaceDeliveries.AsNoTracking().Where(x => x.TenantId == tenantId && x.InvoiceId == id).OrderBy(x => x.AttemptNumber).Select(x => new MarketplaceDeliveryView(x.Id, x.DeliveryType, x.Status, x.ExternalReference, x.ErrorCode, x.CreatedAt)).ToListAsync(cancellationToken);
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == invoice.ProviderConnectionId, cancellationToken);
        return ServiceResult<InvoiceDetailView>.Ok(new(invoice.Id, invoice.OrderId, orderNumber, invoice.PackageId, invoice.ProviderConnectionId, invoice.InvoiceType, invoice.SequencePurpose, Status(invoice.Status), invoice.Currency, invoice.TaxExclusiveTotal, invoice.DiscountTotal, invoice.TaxTotal, invoice.PayableTotal, invoice.Note, DetailInvoiceNumber(invoice.InvoiceNumber, marketplaceInvoiceNumber), invoice.EttnUuid, invoice.DueAt, invoice.IssuedAt, invoice.LastErrorCode, lines, documents, attempts, deliveries, await AllowedActions(invoice, connection, cancellationToken), invoice.Version, connection is null || IntegrationRuntimePolicy.RequiresSensitiveConfirmation(connection), await LinkRevocationViewsAsync(invoice, cancellationToken), await DeliveryRetryViewAsync(invoice, cancellationToken),
            (await InvoiceAdjustmentTracking.ReturnDocumentNotesAsync(db, tenantId, [invoice.Id], cancellationToken)).GetValueOrDefault(invoice.Id))
        { IssuedAtProvider = !string.IsNullOrWhiteSpace(invoice.ExternalReference) });
    }

    public async Task<ServiceResult<InvoiceDetailView>> ValidateAsync(Guid tenantId, Guid id, long expectedVersion, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken);
        if (invoice is null) return NotFound<InvoiceDetailView>(); if (invoice.Version != expectedVersion) return Precondition<InvoiceDetailView>(invoice.Version);
        if (await IsShopifyManualInvoiceAsync(tenantId, invoice, cancellationToken))
            return ServiceResult<InvoiceDetailView>.Fail("SHOPIFY_MANUAL_INVOICE_ONLY", "Shopify belge kayıtları mali taslak olarak doğrulanamaz; panelde yalnızca yüklenen belge ve manuel durum izlenir.", 422);
        if (!InvoiceStateMachine.CanTransition(invoice.Status, InvoiceStatus.Validating)) return ServiceResult<InvoiceDetailView>.Fail("INVOICE_STATE_INVALID", "Fatura mevcut durumdan doğrulanamaz.", 409);
        invoice.Status = InvoiceStatus.Validating; invoice.BumpVersion(); invoice.UpdatedAt = timeProvider.GetUtcNow();
        var issueRefusal = invoice.OriginalInvoiceId is not null
            ? InvoiceIssuePolicy.AdjustmentFlowUnavailable
            : await SaleIssueRefusalAsync(tenantId, invoice, cancellationToken);
        if (issueRefusal is not null)
        {
            // The draft keeps the reason so the workspace shows it; nothing reaches the provider.
            invoice.Status = InvoiceStatus.ValidationFailed; invoice.LastErrorCode = issueRefusal.Code; invoice.BumpVersion(); invoice.UpdatedAt = timeProvider.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);
            return Refuse<InvoiceDetailView>(issueRefusal);
        }
        var policy = await db.InvoicePolicies.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.Id == invoice.InvoicePolicyId, cancellationToken);
        var lines = await db.InvoiceLines.AsNoTracking().Where(x => x.TenantId == tenantId && x.InvoiceId == id).ToListAsync(cancellationToken);
        var failures = new List<string>();
        if (lines.Count == 0 || lines.Any(x => x.Quantity <= 0 || x.LineTotal < 0)) failures.Add("INVOICE_LINES_INVALID");
        if (lines.Sum(x => x.LineTotal) != invoice.PayableTotal || invoice.TaxExclusiveTotal + invoice.TaxTotal != invoice.PayableTotal) failures.Add("INVOICE_TOTAL_MISMATCH");
        if (lines.Any(x => x.UnitSnapshot == "UNSPECIFIED" || x.VatRate != 0 && x.VatAmount <= 0)) failures.Add("FISCAL_CALCULATION_AUTHORITY_REQUIRED");
        // D10: a 0% line carries no VAT, not even a rounding kuruş.
        if (lines.Any(x => x.VatRate == 0 && x.VatAmount != 0)) failures.Add("INVOICE_ZERO_RATE_VAT_INVALID");
        // A line whose VAT rate the marketplace did not report must not be issued at an inferred rate or at 0%: only at
        // its product card's rate (InvoiceLineVatRates), and only when the draft carries exactly that rate.
        var sourceLineIds = lines.Where(x => x.OrderLineId != null).Select(x => x.OrderLineId!.Value).ToList();
        var source = await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == invoice.OrderId)
            .Join(db.PlatformConnections.AsNoTracking(), x => new { x.TenantId, x.ConnectionId }, x => new { x.TenantId, ConnectionId = x.Id }, (order, connection) => new { connection.PlatformCode, order.ConnectionId })
            .SingleOrDefaultAsync(cancellationToken);
        if (sourceLineIds.Count > 0 && source is not null)
        {
            var sourceLines = await db.OrderLines.AsNoTracking().Where(x => x.TenantId == tenantId && sourceLineIds.Contains(x.Id)).ToListAsync(cancellationToken);
            var unreported = sourceLines.Where(x => InvoiceIssuePolicy.IsLineVatRateUnknown(source.PlatformCode, x.SourceSnapshotJson)).Select(x => x.Id).ToHashSet();
            if (unreported.Count > 0)
            {
                var resolvedRates = await InvoiceLineVatRates.ResolveAsync(db, tenantId, source.PlatformCode, source.ConnectionId, sourceLines, cancellationToken);
                if (lines.Any(line => line.OrderLineId is { } orderLineId && unreported.Contains(orderLineId)
                        && resolvedRates.GetValueOrDefault(orderLineId) is var rate && (rate is null || rate != line.VatRate)))
                    failures.Insert(0, InvoiceIssuePolicy.LineVatRateUnknownCode);
            }
        }
        if (invoice.Note != InvoiceAmounts.TurkishInvoiceNote(invoice.PayableTotal)) failures.Add("INVOICE_NOTE_MISMATCH");
        var providerConnection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == invoice.ProviderConnectionId, cancellationToken);
        if (providerConnection is null) failures.Add("ACTIVE_CONNECTION_REQUIRED");
        else if (!IntegrationRuntimePolicy.IsStage(providerConnection) && (Unapproved(policy.RoundingRule) || Unapproved(policy.DueRule) || Unapproved(policy.AdjustmentRule))) failures.Add("FISCAL_POLICY_UNAPPROVED");
        if (invoice.InvoiceType is not ("TEMELFATURA" or "EARSIVFATURA")) failures.Add("INVOICE_TYPE_INVALID");
        InvoiceFiscalDeliveryPackageSnapshot? deliveryPackage = null;
        var receiverSnapshot = await db.InvoicePartySnapshots.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.Role == "RECEIVER", cancellationToken);
        if (receiverSnapshot is not null)
        {
            try
            {
                using var snapshot = JsonDocument.Parse(_partyProtector.Unprotect(receiverSnapshot.ProtectedContent));
                deliveryPackage = ReadFiscalDeliveryPackage(snapshot.RootElement);
                // The identifier checked here is the one the provider payload will carry.
                var receiverCustomer = SnapshotString(snapshot.RootElement, "CustomerSnapshotJson");
                var receiverAddress = SnapshotString(snapshot.RootElement, "InvoiceAddressSnapshotJson");
                if (RecipientIdentityRefusal(invoice.InvoiceType, receiverCustomer, receiverAddress) is { } recipientRefusal)
                    failures.Add(recipientRefusal.Code);
                else if (!RecipientTaxIdentityIsValid(invoice.InvoiceType, receiverCustomer, receiverAddress))
                    failures.Add(InvoiceIssuePolicy.RecipientTaxIdInvalidCode);
            }
            catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or JsonException)
            {
                failures.Add("INVOICE_PARTY_SNAPSHOT_INVALID");
            }
        }
        if (invoice.InvoiceType == "EARSIVFATURA")
        {
            // Order-level invoices intentionally keep PackageId null so the
            // order's one-invoice guard and all-package marketplace delivery
            // remain intact. E-Archive delivery data is frozen in the receiver
            // snapshot when the invoice is drafted.
            if (deliveryPackage is null && invoice.PackageId is { } packageId)
            {
                var package = await db.ShipmentPackages.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && x.Id == packageId)
                    .Select(x => new { x.ExternalPackageId, x.CargoProviderExternalId, x.StatusOccurredAt })
                    .SingleOrDefaultAsync(cancellationToken);
                if (package is not null)
                    deliveryPackage = new(package.ExternalPackageId, package.CargoProviderExternalId,
                        await FiscalSentAtAsync(db, tenantId, packageId, package.StatusOccurredAt, cancellationToken));
            }

            if (deliveryPackage is null)
                failures.Add("EFATURAM_INTERNET_SALE_PACKAGE_REQUIRED");
            // B14A-09: a frozen package without a readable sent date is that, not an unknown carrier.
            else if (deliveryPackage.StatusOccurredAt is null)
                failures.Add(DeliveryPackageSnapshotInvalidCode);
            else if (!IsValidFiscalDeliveryPackage(deliveryPackage))
                failures.Add("EFATURAM_CARRIER_CATALOG_MISS");
        }
        invoice.Status = failures.Count == 0 ? InvoiceStatus.Ready : InvoiceStatus.ValidationFailed; invoice.LastErrorCode = failures.FirstOrDefault(); invoice.BumpVersion(); invoice.UpdatedAt = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        return await GetAsync(tenantId, id, cancellationToken);
    }

    public Task<ServiceResult<Guid>> EnqueueSubmitAsync(Guid tenantId, Guid id, long expectedVersion, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        EnqueueSubmitAsync(tenantId, id, expectedVersion, idempotencyKey, correlationId, bulk: false, cancellationToken);

    // bulk: the submission is one of a bulk confirmation, so its job yields to single user actions in the user lane.
    private async Task<ServiceResult<Guid>> EnqueueSubmitAsync(Guid tenantId, Guid id, long expectedVersion, string idempotencyKey, string correlationId, bool bulk, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken);
        if (invoice is null) return NotFound<Guid>();
        if (invoice.Version != expectedVersion) return Precondition<Guid>(invoice.Version);
        // E-Faturam 105: the buyer rejected the commercial invoice E-Faturam holds; it is never sent again.
        if (InvoiceProblemNoticePolicy.IsBuyerRejected(invoice.Status, invoice.LastErrorCode)) return BuyerRejected<Guid>();
        if (await IsShopifyManualInvoiceAsync(tenantId, invoice, cancellationToken))
            return ServiceResult<Guid>.Fail("SHOPIFY_MANUAL_INVOICE_ONLY", "Shopify manuel belge kayıtları E-Faturam’a gönderilemez.", 422);
        if (await IsMarketplaceInvoiceCreationDisabledAsync(tenantId, invoice.OrderId, cancellationToken))
            return ServiceResult<Guid>.Fail(MarketplaceInvoiceCreationPolicy.DisabledErrorCode, MarketplaceInvoiceCreationPolicy.DisabledMessage, 422);
        // Drafts validated before these gates existed must not reach the provider either.
        if ((invoice.OriginalInvoiceId is not null ? InvoiceIssuePolicy.AdjustmentFlowUnavailable : await SaleIssueRefusalAsync(tenantId, invoice, cancellationToken)) is { } submitRefusal)
            return Refuse<Guid>(submitRefusal);
        var safePreProviderRetry = CanRetryPreProviderFailure(invoice.Status, invoice.LastErrorCode, invoice.ExternalReference);
        if (invoice.Status != InvoiceStatus.Ready && !safePreProviderRetry)
            return ServiceResult<Guid>.Fail("INVOICE_STATE_INVALID", "Fatura mevcut durumdan E-Faturam gönderimine geçemez.", 409);
        if (invoice.Status == InvoiceStatus.Submitting)
        {
            // A retryable refusal (sign-in, quota) leaves its own job scheduled; a second job would race it.
            var needle = invoice.Id.ToString();
            var activeSubmitJobId = await db.IntegrationJobs.AsNoTracking()
                .Where(job => job.TenantId == tenantId && (job.JobType == InvoicingJobTypes.InvoiceSubmit || job.JobType == InvoicingJobTypes.StageCapabilityProbe)
                    && job.PayloadJson.Contains(needle) && (job.Status == JobStatus.Pending || job.Status == JobStatus.Leased || job.Status == JobStatus.RetryScheduled))
                .Select(job => (Guid?)job.Id).FirstOrDefaultAsync(cancellationToken);
            if (activeSubmitJobId is { } activeJobId) return ServiceResult<Guid>.Ok(activeJobId);
        }
        if (!await WriteGates(tenantId, invoice.ProviderConnectionId, InvoicingCapabilities.InvoiceSubmit, cancellationToken)) return CapabilityUnknown<Guid>(InvoicingCapabilities.InvoiceSubmit);
        var now = timeProvider.GetUtcNow();
        var previousErrorCode = invoice.LastErrorCode;
        invoice.Status = InvoiceStatus.Submitting; invoice.LastErrorCode = null;
        invoice.IssuedAt ??= now; invoice.UpdatedAt = now; invoice.BumpVersion();
        if (safePreProviderRetry)
            db.AuditLogs.Add(new AuditLog { TenantId = tenantId, Action = "EFATURAM_PRE_PROVIDER_RETRY_ENQUEUED", TargetType = "Invoice", TargetId = invoice.Id.ToString("D"), Reason = $"no-external-reference:{previousErrorCode}", CorrelationId = correlationId, CreatedAt = now });
        return await AddJob(invoice, InvoicingJobTypes.InvoiceSubmit, idempotencyKey, correlationId, cancellationToken, bulk: bulk);
    }
    public async Task<ServiceResult<Guid>> EnqueueStageCapabilityProbeAsync(Guid tenantId, Guid id, long expectedVersion, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken);
        if (invoice is null) return NotFound<Guid>();
        if (invoice.Version != expectedVersion) return Precondition<Guid>(invoice.Version);
        if (await IsShopifyManualInvoiceAsync(tenantId, invoice, cancellationToken)) return ServiceResult<Guid>.Fail("SHOPIFY_MANUAL_INVOICE_ONLY", "Shopify manuel belge kayıtlarında provider testi yapılamaz.", 422);
        if (await IsMarketplaceInvoiceCreationDisabledAsync(tenantId, invoice.OrderId, cancellationToken))
            return ServiceResult<Guid>.Fail(MarketplaceInvoiceCreationPolicy.DisabledErrorCode, MarketplaceInvoiceCreationPolicy.DisabledMessage, 422);
        var safeReplay = IsSafeStageReplay(invoice.Status, invoice.LastErrorCode, invoice.ExternalReference);
        if (invoice.Status != InvoiceStatus.Ready && !safeReplay || invoice.InvoiceType != "EARSIVFATURA" || !string.IsNullOrWhiteSpace(invoice.ExternalReference)) return ServiceResult<Guid>.Fail("STAGE_INVOICE_FIXTURE_INVALID", "Bu test işlemi yalnız gönderilmemiş, hazır bir test faturasında çalışır.", 409);
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == invoice.ProviderConnectionId && x.PlatformCode == "TRENDYOL_EFATURAM", cancellationToken);
        if (connection is null || !string.Equals(connection.Environment, "STAGE", StringComparison.OrdinalIgnoreCase) || !string.Equals(connection.ExternalStoreId, "Ravencia - Ravencia", StringComparison.Ordinal)) return ServiceResult<Guid>.Fail("STAGE_INVOICE_FIXTURE_REQUIRED", "Bu test işlemi yalnız E-Faturam test hesabındaki faturada çalışır.", 422);
        // The probe submits a test invoice to the provider: both write switches apply to the test account too (owner decision, 10 Dec 2026).
        if (!configuration.GetValue<bool>("FeatureFlags:ExternalWrites") || !ConnectionWritesEnabled(connection.SettingsJson))
            return ServiceResult<Guid>.Fail("EXTERNAL_WRITES_DISABLED", "Global veya connection dış yazma anahtarı kapalı; test faturası gönderilmedi.", 422);
        invoice.Status = InvoiceStatus.Submitting; invoice.IssuedAt ??= timeProvider.GetUtcNow(); invoice.UpdatedAt = timeProvider.GetUtcNow(); invoice.BumpVersion();
        db.AuditLogs.Add(new AuditLog { TenantId = tenantId, Action = "EFATURAM_STAGE_CAPABILITY_PROBE_ENQUEUED", TargetType = "Invoice", TargetId = invoice.Id.ToString("D"), Reason = safeReplay ? "no-external-reference-authentication-replay" : "auditli-stage-test-order", CorrelationId = correlationId, CreatedAt = timeProvider.GetUtcNow() });
        return await AddJob(invoice, InvoicingJobTypes.StageCapabilityProbe, idempotencyKey, correlationId, cancellationToken);
    }
    public async Task<ServiceResult<Guid>> EnqueueCancellationAsync(Guid tenantId, Guid id, long expectedVersion, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken);
        if (invoice is null) return NotFound<Guid>();
        if (await IsShopifyManualInvoiceAsync(tenantId, invoice, cancellationToken)) return ServiceResult<Guid>.Fail("SHOPIFY_MANUAL_INVOICE_ONLY", "Shopify manuel belge kayıtlarında dış iptal işlemi yapılamaz.", 422);
        if (invoice.InvoiceType != "EARSIVFATURA") return ServiceResult<Guid>.Fail("EINVOICE_CANCELLATION_WORKFLOW_REQUIRED", "Bu otomatik iptal servisi yalnız E-Arşiv faturalar içindir; E-Fatura için mevzuata uygun itiraz/iptal süreci manuel yürütülmelidir.", 422);
        // The cancellation and the stop of the waiting deliveries are saved in one transaction.
        // A refused cancellation, or a pending one whose job ended, is requested again; a running one is waited for.
        // An issued invoice in the owner's review is cancelled only for a cancelled order or an open adjustment notice (A-2).
        var fromReview = invoice.Status == InvoiceStatus.ManualReview;
        if (fromReview ? !await CancellationFromReviewAllowedAsync(invoice, cancellationToken)
                : !InvoiceCancellationOutcomePolicy.CanRequest(invoice.Status, await HasActiveInvoiceJobAsync(tenantId, invoice.Id, cancellationToken)))
            return ServiceResult<Guid>.Fail("INVOICE_STATE_INVALID", invoice.Status == InvoiceStatus.CancellationPending
                ? "Bu faturanın iptal işlemi hâlâ sürüyor. Birkaç dakika bekleyip tekrar deneyin."
                : fromReview
                    ? "İncelemedeki fatura yalnız siparişi iptal edildiyse veya düzeltme uyarısı açıksa iptal edilebilir."
                    : "Fatura mevcut durumdan bu işleme geçemez.", 409);
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        InvoiceStatus[] cancellable = fromReview
            ? [InvoiceStatus.ManualReview]
            : [InvoiceStatus.Accepted, InvoiceStatus.Completed, InvoiceStatus.AdjustmentRequired, InvoiceStatus.CancellationRejected, InvoiceStatus.CancellationPending];
        var queued = await EnqueueWrite(tenantId, id, expectedVersion, idempotencyKey, correlationId, InvoicingJobTypes.InvoiceCancellation, InvoicingCapabilities.InvoiceCancel, cancellable, InvoiceStatus.CancellationPending, cancellationToken);
        if (!queued.Succeeded) return queued;
        // A delivery still waiting in the queue would send the link of an invoice that is being cancelled.
        if (await InvoiceAdjustmentTracking.CancelPendingDeliveryJobsAsync(db, tenantId, id, timeProvider.GetUtcNow(), cancellationToken) > 0)
            await SaveSkippingJobsTakenMeanwhileAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return queued;
    }

    // A waiting delivery job a worker leased (or an operator changed) between the read and this save keeps its new
    // state: the delivery itself refuses an invoice in cancellation (InvoiceDeliveryGuardPolicy). The other changes are saved.
    private async Task SaveSkippingJobsTakenMeanwhileAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return;
            }
            catch (DbUpdateConcurrencyException exception)
            {
                var jobs = exception.Entries.Where(entry => entry.Entity is IntegrationJob).ToList();
                if (jobs.Count == 0 || jobs.Count != exception.Entries.Count) throw;
                foreach (var entry in jobs) entry.State = EntityState.Detached;
            }
        }
    }

    public async Task<ServiceResult<Guid>> EnqueueReconcileAsync(Guid tenantId, Guid id, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken); if (invoice is null) return NotFound<Guid>();
        if (await IsShopifyManualInvoiceAsync(tenantId, invoice, cancellationToken)) return ServiceResult<Guid>.Fail("SHOPIFY_MANUAL_INVOICE_ONLY", "Shopify manuel belge kayıtları için dış provider eşitlemesi kullanılamaz.", 422);
        if (invoice.Status is not (InvoiceStatus.UnknownResult or InvoiceStatus.Submitted or InvoiceStatus.MarketplacePending or InvoiceStatus.MarketplaceFailed or InvoiceStatus.CancellationPending)) return ServiceResult<Guid>.Fail("INVOICE_STATE_INVALID", "Bu durumda provider reconciliation çalıştırılamaz.", 409);
        // Without a provider reference the status query cannot run; the job would only be rejected.
        if (!CanReconcileWithProvider(invoice.Status, invoice.ExternalReference))
            return ServiceResult<Guid>.Fail("INVOICE_REMOTE_REFERENCE_MISSING", "Sağlayıcıdan fatura referansı alınmadığı için durum sorgulanamaz. E-Faturam portalında bu faturanın olmadığını doğruladıysanız 'Sağlayıcıda Fatura Yok, Yeniden Gönder' işlemini kullanın.", 409);
        if (!await ReadGate(tenantId, invoice.ProviderConnectionId, InvoicingCapabilities.InvoiceStatusRead, cancellationToken)) return CapabilityUnknown<Guid>(InvoicingCapabilities.InvoiceStatusRead);
        return await AddJob(invoice, InvoicingJobTypes.InvoiceReconcile, idempotencyKey, correlationId, cancellationToken);
    }

    public Task<ServiceResult<Guid>> EnqueueDeliveryAsync(Guid tenantId, Guid id, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        EnqueueDeliveryAsync(tenantId, id, idempotencyKey, correlationId, bulk: false, cancellationToken);

    // ownerRetry: the owner's "Tekrar Gönder" (RetryDeliveryAsync), checked by InvoiceDeliveryRetryReader. It also sends a
    // MarketplacePending invoice that sent nothing (no delivery state), and reopens a delivery the marketplace refused
    // (FAILED) so the job reads the package again before writing.
    private async Task<ServiceResult<Guid>> EnqueueDeliveryAsync(Guid tenantId, Guid id, string idempotencyKey, string correlationId, bool bulk, CancellationToken cancellationToken, bool ownerRetry = false)
    {
        var invoice = await db.Invoices.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken); if (invoice is null) return NotFound<Guid>();
        if (await IsShopifyManualInvoiceAsync(tenantId, invoice, cancellationToken)) return ServiceResult<Guid>.Fail("SHOPIFY_MANUAL_INVOICE_ONLY", "Shopify manuel belge kayıtları pazaryeri fatura aktarımına gönderilemez.", 422);
        // At most one delivery job of an invoice waits or runs at a time, whatever key asked for it
        // (InvoiceDeliveryJobHygiene): a second request gets that job and changes nothing.
        if (await InvoiceDeliveryJobHygiene.OpenJobAsync(db, tenantId, invoice.Id, cancellationToken) is { } openJob) return ServiceResult<Guid>.Ok(openJob);
        // A cancelled order's issued invoice is not sent to the marketplace (scan A-2): it needs its e-Arşiv cancellation.
        if (await OrderCancelledAsync(tenantId, invoice.OrderId, cancellationToken))
            return ServiceResult<Guid>.Fail("INVOICE_STATE_INVALID", "Sipariş iptal edildi; fatura pazaryerine iletilmez. Faturanın e-Arşiv iptali gerekli.", 409);
        // A pending invoice, or one the automatic recovery put in review once it ran out (review 2 Dec 2026): an uncertain
        // delivery of it is sent at once as the owner's action, whatever the automatic window says.
        var reviewAfterRecovery = invoice.Status == InvoiceStatus.ManualReview && invoice.LastErrorCode == InvoiceMarketplaceRetryPolicy.AutomaticRecoveryExhausted;
        var ownStates = ownerRetry && (invoice.Status == InvoiceStatus.MarketplacePending || reviewAfterRecovery)
            ? await db.MarketplaceDeliveryStates.AsNoTracking().Where(state => state.TenantId == tenantId && state.InvoiceId == invoice.Id)
                .Select(state => new { state.Status, state.ConnectionId }).ToListAsync(cancellationToken)
            : [];
        var pendingWithoutState = ownerRetry && invoice.Status == InvoiceStatus.MarketplacePending && ownStates.Count == 0;
        // n11, Pazarama, PTT AVM: the owner sends again a delivery whose answer was lost (report item 11). Its state is
        // reopened below; the job reads the package (PTT AVM) or sends a link that replaces the earlier one (n11, Pazarama).
        var uncertainConnectionIds = ownStates.Select(state => state.ConnectionId).Distinct().ToArray();
        var pendingUncertain = ownStates.Any(state => state.Status == "UNKNOWN")
            && ownStates.All(state => InvoiceDeliveryAutoRetryPolicy.StateAllowsOwnerRetry(state.Status, uncertainRetried: true))
            && (await db.PlatformConnections.AsNoTracking().Where(connection => connection.TenantId == tenantId && uncertainConnectionIds.Contains(connection.Id))
                .Select(connection => connection.PlatformCode).ToListAsync(cancellationToken)).All(InvoiceDeliveryAutoRetryPolicy.RetriesUncertainDelivery);
        if (!InvoiceMarketplaceRetryPolicy.CanRetryDelivery(invoice.Status, invoice.LastErrorCode) && !pendingWithoutState && !pendingUncertain) return ServiceResult<Guid>.Fail("INVOICE_STATE_INVALID", "Fatura pazaryerine iletime hazır değil.", 409);
        if (!await db.InvoiceDocuments.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.PermanentUrl != null, cancellationToken)) return ServiceResult<Guid>.Fail("INVOICE_PERMANENT_LINK_REQUIRED", "Pazaryerine iletim için kalıcı HTTPS fatura bağlantısı henüz hazır değil.", 409);
        // The packages the delivery job targets: one a resend or a split replaced is left out.
        var packages = await InvoicingJobProcessor.DeliveryTargetPackages(db, tenantId, invoice).ToListAsync(cancellationToken);
        if (packages.Count == 0) return Invalid<Guid>("packageId", "Faturaya bağlı etkin pazaryeri paketi bulunamadı.");
        var marketplaceConnectionIds = packages.Select(item => item.ConnectionId).Distinct().ToArray();
        var environments = await db.PlatformConnections.AsNoTracking()
            .Where(connection => connection.TenantId == tenantId && (connection.Id == invoice.ProviderConnectionId || marketplaceConnectionIds.Contains(connection.Id)))
            .Select(connection => new { connection.Id, connection.Environment })
            .ToDictionaryAsync(connection => connection.Id, connection => connection.Environment, cancellationToken);
        environments.TryGetValue(invoice.ProviderConnectionId, out var providerEnvironment);
        foreach (var connectionId in marketplaceConnectionIds)
        {
            environments.TryGetValue(connectionId, out var marketplaceEnvironment);
            if (!InvoiceDeliveryEnvironmentPolicy.IsCompatible(providerEnvironment, marketplaceEnvironment))
                return ServiceResult<Guid>.Fail(InvoiceDeliveryEnvironmentPolicy.MismatchErrorCode,
                    InvoiceDeliveryEnvironmentPolicy.DescribeMismatch(providerEnvironment, marketplaceEnvironment), 409);
            if (!await WriteGates(tenantId, connectionId, InvoicingCapabilities.InvoiceDeliver, cancellationToken)) return CapabilityUnknown<Guid>(InvoicingCapabilities.InvoiceDeliver);
        }
        var manualDeliveryRetry = InvoiceMarketplaceRetryPolicy.IsOwnerApprovedRetry(invoice.LastErrorCode);
        var packageIds = packages.Select(item => item.Id).ToArray();
        var deliveryStates = await db.MarketplaceDeliveryStates
            .Where(item => item.TenantId == tenantId && item.InvoiceId == id && packageIds.Contains(item.PackageId!.Value))
            .ToListAsync(cancellationToken);
        if (invoice.LastErrorCode == InvoiceMarketplaceRetryPolicy.RepeatedRemoteFailure)
        {
            foreach (var state in deliveryStates.Where(state => state.Status == "FAILED" && state.ErrorCode == InvoiceMarketplaceRetryPolicy.RepeatedRemoteFailure))
            {
                state.Status = "UNKNOWN";
                state.UpdatedAt = timeProvider.GetUtcNow();
                state.BumpVersion();
            }
        }
        // The owner sends again a delivery the marketplace refused: the state is reopened as retryable (recorded in its
        // history), and the job reads the package before it writes, so an invoice that is there is not sent twice.
        // An uncertain one (n11, Pazarama, PTT AVM) stays UNKNOWN with the owner's code, so its job settles it at once
        // instead of waiting for the automatic schedule: PTT AVM by reading the order first, n11 and Pazarama by sending
        // the link again, which replaces the earlier one.
        if (ownerRetry && pendingUncertain)
            foreach (var state in deliveryStates.Where(state => state.Status == "UNKNOWN"))
                InvoiceAdjustmentTracking.AppendDeliveryHistory(db, state, "UNKNOWN", state.ExternalReference, InvoiceDeliveryAutoRetryPolicy.OwnerRetryCode, timeProvider.GetUtcNow());
        if (ownerRetry)
            foreach (var state in deliveryStates.Where(state => state.Status == "FAILED"))
                InvoiceAdjustmentTracking.AppendDeliveryHistory(db, state, "RETRYABLE_FAILURE", state.ExternalReference, InvoiceDeliveryAutoRetryPolicy.OwnerRetryCode, timeProvider.GetUtcNow());
        // The owner sends again a delivery whose automatic recovery ran out: its automatic count starts again.
        if (invoice.LastErrorCode == InvoiceMarketplaceRetryPolicy.AutomaticRecoveryExhausted)
        {
            InvoiceDeliveryRetryReader.RecordManualAttempt(invoice, timeProvider.GetUtcNow());
            invoice.LastErrorCode = null;
        }
        invoice.Status = InvoiceStatus.MarketplacePending; invoice.UpdatedAt = timeProvider.GetUtcNow(); invoice.BumpVersion();
        // The reason the automatic delivery was skipped no longer holds once the user sends it.
        if (InvoiceMarketplaceAutoDeliveryPolicy.IsSkipCode(invoice.LastErrorCode)) invoice.LastErrorCode = null;
        return await AddJob(invoice, InvoicingJobTypes.MarketplaceDelivery, idempotencyKey, correlationId, cancellationToken, packages[0].ConnectionId, manualDeliveryRetry, bulk);
    }

    internal const string RetryDeliveryAction = "RETRY_DELIVERY";

    private async Task<InvoiceDeliveryRetryView?> DeliveryRetryViewAsync(Invoice invoice, CancellationToken cancellationToken) =>
        (await InvoiceDeliveryRetryReader.LoadAsync(db, invoice.TenantId, [invoice.Id], timeProvider.GetUtcNow(), cancellationToken)).GetValueOrDefault(invoice.Id)?.View;

    // The manual "Tekrar Dene" runs the scheduler's retry at once and starts its count again: a missing document is
    // fetched from E-Faturam (the delivery follows it), a stored one is delivered under the usual gates. The delivery job's
    // state machine still refuses a second write to a package that was STARTED, SUBMITTED or CONFIRMED.
    // Two requests at once run one after the other: the invoice row stays locked from the "no job running" check until
    // the job is queued, so the second one sees the first one's job and gets 409 instead of queueing another.
    public async Task<ServiceResult<Guid>> RetryDeliveryAsync(Guid tenantId, Guid id, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        await db.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM billing.invoices WHERE "TenantId" = {tenantId} AND "Id" = {id} FOR UPDATE""", cancellationToken);
        var result = await RetryDeliveryLockedAsync(tenantId, id, idempotencyKey, correlationId, cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private async Task<ServiceResult<Guid>> RetryDeliveryLockedAsync(Guid tenantId, Guid id, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken); if (invoice is null) return NotFound<Guid>();
        if (await IsShopifyManualInvoiceAsync(tenantId, invoice, cancellationToken)) return ServiceResult<Guid>.Fail("SHOPIFY_MANUAL_INVOICE_ONLY", "Shopify manuel belge kayıtları pazaryeri fatura aktarımına gönderilemez.", 422);
        // The request's key names this attempt; a long one is hashed so the job keys stay within their 256 characters.
        var retryKey = $"delivery-retry:manual:{(idempotencyKey.Length <= 96 ? idempotencyKey : Hash(idempotencyKey)[..32])}";
        var fetchKey = $"{InvoicingJobTypes.InvoiceDocumentFetch}:{invoice.Id}:{retryKey}";
        var deliveryKey = $"{InvoicingJobTypes.MarketplaceDelivery}:{invoice.Id}:{retryKey}";
        var replay = await db.IntegrationJobs.AsNoTracking()
            .Where(job => job.TenantId == tenantId && (job.JobDedupKey == fetchKey || job.JobDedupKey == deliveryKey))
            .Select(job => (Guid?)job.Id).FirstOrDefaultAsync(cancellationToken);
        if (replay is { } replayedJob) return ServiceResult<Guid>.Ok(replayedJob);
        var now = timeProvider.GetUtcNow();
        var entry = (await InvoiceDeliveryRetryReader.LoadAsync(db, tenantId, [invoice.Id], now, cancellationToken)).GetValueOrDefault(invoice.Id);
        if (entry is null) return ServiceResult<Guid>.Fail(InvoiceDeliveryAutoRetryPolicy.NotApplicableCode, "Bu faturada yeniden denenecek bir belge alma veya pazaryerine iletim yok.", 409);
        if (entry.HasActiveJob) return ServiceResult<Guid>.Fail(InvoiceDeliveryAutoRetryPolicy.AlreadyRunningCode, "Bu faturanın belge alma veya iletim işi zaten sürüyor; bitmesini bekleyin.", 409);
        if (entry.EffectiveOwnerNeed == InvoiceDeliveryRetryNeed.Deliver)
        {
            // Only the issued invoice's stored link is sent again; no invoice is issued here.
            var delivery = await EnqueueDeliveryAsync(tenantId, id, retryKey, correlationId, bulk: false, cancellationToken, ownerRetry: true);
            if (!delivery.Succeeded) return delivery;
            InvoiceDeliveryRetryReader.RecordManualAttempt(invoice, now);
            await db.SaveChangesAsync(cancellationToken);
            return delivery;
        }
        // A read of the invoice E-Faturam already holds, like the fetch after acceptance.
        InvoiceDeliveryRetryReader.RecordManualAttempt(invoice, now);
        var job = InvoiceDeliveryRetryReader.NewDocumentFetchJob(invoice, retryKey,
            InvoiceJobPriority(InvoicingJobTypes.MarketplaceDelivery), correlationId, now, "user");
        db.IntegrationJobs.Add(job);
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<Guid>.Ok(job.Id);
    }

    public async Task<ServiceResult<(Stream Content, string MimeType, string FileName)>> OpenDocumentAsync(Guid tenantId, Guid invoiceId, Guid documentId, CancellationToken cancellationToken)
    {
        var row = await (from document in db.InvoiceDocuments.AsNoTracking()
                         join asset in db.FileAssets.AsNoTracking() on new { document.TenantId, Id = document.FileAssetId } equals new { asset.TenantId, asset.Id }
                         where document.TenantId == tenantId && document.InvoiceId == invoiceId && document.Id == documentId
                            && db.Invoices.Any(invoice => invoice.TenantId == tenantId && invoice.Id == document.InvoiceId
                                && db.Orders.Any(order => order.TenantId == tenantId && order.Id == invoice.OrderId
                                    && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == order.ConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")))
                                && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == invoice.ProviderConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")))
                         select new { asset.RelativePath, asset.MimeType, asset.OriginalNameSafe }).SingleOrDefaultAsync(cancellationToken);
        return row is null ? NotFound<(Stream, string, string)>() : ServiceResult<(Stream, string, string)>.Ok((await files.OpenReadAsync(tenantId, row.RelativePath, cancellationToken), row.MimeType, row.OriginalNameSafe ?? $"invoice-{documentId:N}"));
    }

    private async Task<ServiceResult<Guid>> EnqueueWrite(Guid tenantId, Guid id, long expectedVersion, string idempotencyKey, string correlationId, string jobType, string capability, InvoiceStatus[] states, InvoiceStatus next, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken); if (invoice is null) return NotFound<Guid>(); if (invoice.Version != expectedVersion) return Precondition<Guid>(invoice.Version);
        if (await IsShopifyManualInvoiceAsync(tenantId, invoice, cancellationToken)) return ServiceResult<Guid>.Fail("SHOPIFY_MANUAL_INVOICE_ONLY", "Shopify manuel belge kayıtlarında dış fatura işlemi yapılamaz.", 422);
        if (!states.Contains(invoice.Status) || !InvoiceStateMachine.CanTransition(invoice.Status, next)) return ServiceResult<Guid>.Fail("INVOICE_STATE_INVALID", "Fatura mevcut durumdan bu işleme geçemez.", 409);
        if (!await WriteGates(tenantId, invoice.ProviderConnectionId, capability, cancellationToken)) return CapabilityUnknown<Guid>(capability);
        invoice.Status = next; invoice.UpdatedAt = timeProvider.GetUtcNow(); if (jobType == InvoicingJobTypes.InvoiceSubmit) invoice.IssuedAt ??= invoice.UpdatedAt; invoice.BumpVersion(); return await AddJob(invoice, jobType, idempotencyKey, correlationId, cancellationToken);
    }

    private async Task<ServiceResult<Guid>> AddJob(Invoice invoice, string jobType, string idempotencyKey, string correlationId, CancellationToken cancellationToken, Guid? connectionId = null, bool manualDeliveryRetry = false, bool bulk = false)
    {
        var dedup = $"{jobType}:{invoice.Id}:{idempotencyKey}";
        var payload = JsonSerializer.Serialize(new { invoiceId = invoice.Id, manualDeliveryRetry });
        // J4 (KUYRUK-8): a job with this key in any state is the job.
        var enqueued = await Jobs.JobEnqueuer.EnqueueAsync(db, new IntegrationJobRequest(invoice.TenantId, connectionId ?? invoice.ProviderConnectionId, jobType, payload, dedup, correlationId, timeProvider.GetUtcNow()) { EffectIdempotencyKey = $"{jobType}:{invoice.Id}:{idempotencyKey}", Priority = InvoiceJobPriority(jobType, bulk) }, JobDedupPolicy.ReuseAnyWithKey, cancellationToken);
        if (!enqueued.Created) return ServiceResult<Guid>.Ok(enqueued.JobId);
        await db.SaveChangesAsync(cancellationToken); return ServiceResult<Guid>.Ok(enqueued.JobId);
    }

    // Submission and delivery run in the user lane: a single request ahead of everything, a bulk or automatic one
    // after the single requests there, so a large batch cannot hold up the next click.
    internal static int InvoiceJobPriority(string jobType, bool bulk = false) =>
        jobType is InvoicingJobTypes.InvoiceSubmit or InvoicingJobTypes.MarketplaceDelivery ? JobPriorityPolicy.ForUserLane(bulk) : 0;

    // The order's own status says CANCELLED; any other status (or none) is not read as cancelled.
    private Task<bool> OrderCancelledAsync(Guid tenantId, Guid orderId, CancellationToken cancellationToken) =>
        db.Orders.AsNoTracking().AnyAsync(order => order.TenantId == tenantId && order.Id == orderId
            && (order.DerivedStatus == "CANCELLED" || order.DerivedStatus == "CANCELED"), cancellationToken);

    // Scan A-2: an issued e-Archive in review whose order was cancelled, or whose adjustment notice the invoice scan opened.
    private async Task<bool> CancellationFromReviewAllowedAsync(Invoice invoice, CancellationToken cancellationToken)
    {
        if (!InvoiceCancellationOutcomePolicy.CanRequestFromReview(invoice.Status, invoice.InvoiceType, invoice.ExternalReference, issuedAtProvider: true, orderCancelled: true, adjustmentNoticeOpen: true)) return false;
        // Issued for certain: the provider answered a submission with success, or its document was fetched.
        var issued = await db.InvoiceSubmissionAttempts.AsNoTracking().AnyAsync(attempt => attempt.TenantId == invoice.TenantId && attempt.InvoiceId == invoice.Id && attempt.Outcome == "SUCCEEDED", cancellationToken)
            || await db.InvoiceDocuments.AsNoTracking().AnyAsync(document => document.TenantId == invoice.TenantId && document.InvoiceId == invoice.Id, cancellationToken);
        if (!issued) return false;
        var orderCancelled = await OrderCancelledAsync(invoice.TenantId, invoice.OrderId, cancellationToken);
        var noticeKey = InvoiceAdjustmentTracking.AdjustmentIssueKey(invoice.Id);
        var noticeOpen = !orderCancelled && await db.OperationalIssues.AsNoTracking().AnyAsync(issue => issue.TenantId == invoice.TenantId && issue.DedupeKey == noticeKey
            && issue.Code == InvoiceAdjustmentTracking.AdjustmentRequiredCode && issue.Status == IssueStatus.Open, cancellationToken);
        return InvoiceCancellationOutcomePolicy.CanRequestFromReview(invoice.Status, invoice.InvoiceType, invoice.ExternalReference, issued, orderCancelled, noticeOpen);
    }

    private async Task<IReadOnlyList<string>> AllowedActions(Invoice invoice, PlatformConnection? connection, CancellationToken cancellationToken)
    {
        if (ShopifyManualInvoicePolicy.IsManualOnly(connection?.PlatformCode, invoice.SequencePurpose)
            || await IsShopifyManualInvoiceAsync(invoice.TenantId, invoice, cancellationToken)) return [];
        var actions = new List<string>(); if (invoice.Status is InvoiceStatus.Draft or InvoiceStatus.ValidationFailed) actions.Add("VALIDATE");
        if ((invoice.Status == InvoiceStatus.Ready || CanRetryPreProviderFailure(invoice.Status, invoice.LastErrorCode, invoice.ExternalReference)) && await WriteGates(invoice.TenantId, invoice.ProviderConnectionId, InvoicingCapabilities.InvoiceSubmit, cancellationToken)) actions.Add("SUBMIT");
        if (AllowsStageCapabilityProbe(invoice.Status, invoice.LastErrorCode, invoice.ExternalReference, invoice.InvoiceType, connection)) actions.Add("STAGE_CAPABILITY_PROBE");
        if (invoice.Status is (InvoiceStatus.UnknownResult or InvoiceStatus.Submitted) && CanReconcileWithProvider(invoice.Status, invoice.ExternalReference) && await ReadGate(invoice.TenantId, invoice.ProviderConnectionId, InvoicingCapabilities.InvoiceStatusRead, cancellationToken)) actions.Add("RECONCILE");
        // A delivery stopped for the owner's review (InvoiceMarketplaceRetryPolicy.IsDeliveryReview) is sent again only from here.
        // A cancelled order's invoice is offered no delivery (EnqueueDeliveryAsync refuses it, scan A-2).
        if ((invoice.Status is (InvoiceStatus.Accepted or InvoiceStatus.MarketplaceFailed) || InvoiceMarketplaceRetryPolicy.IsDeliveryReview(invoice.Status, invoice.LastErrorCode))
            && !await OrderCancelledAsync(invoice.TenantId, invoice.OrderId, cancellationToken))
        {
            var packageConnections = await db.ShipmentPackages.AsNoTracking()
                .Where(item => item.TenantId == invoice.TenantId && (invoice.PackageId == null
                    ? item.OrderId == invoice.OrderId && item.Status != ShipmentPackageStatus.Cancelled
                    : item.Id == invoice.PackageId.Value))
                .Select(item => item.ConnectionId).Distinct().ToListAsync(cancellationToken);
            var permanentLinkReady = await db.InvoiceDocuments.AsNoTracking().AnyAsync(x => x.TenantId == invoice.TenantId && x.InvoiceId == invoice.Id && x.PermanentUrl != null, cancellationToken);
            var providerEnvironment = await db.PlatformConnections.AsNoTracking().Where(item => item.TenantId == invoice.TenantId && item.Id == invoice.ProviderConnectionId).Select(item => item.Environment).SingleOrDefaultAsync(cancellationToken);
            var allConnectionsReady = packageConnections.Count > 0;
            foreach (var packageConnectionId in packageConnections)
            {
                var environment = await db.PlatformConnections.AsNoTracking().Where(item => item.TenantId == invoice.TenantId && item.Id == packageConnectionId).Select(item => item.Environment).SingleOrDefaultAsync(cancellationToken);
                allConnectionsReady &= InvoiceDeliveryEnvironmentPolicy.IsCompatible(providerEnvironment, environment)
                    && await WriteGates(invoice.TenantId, packageConnectionId, InvoicingCapabilities.InvoiceDeliver, cancellationToken);
            }
            // "Tekrar Dene" stands for the document fetch and the delivery while the invoice is in the retry; the plain
            // delivery would only repeat it next to it.
            var retry = (await InvoiceDeliveryRetryReader.LoadAsync(db, invoice.TenantId, [invoice.Id], timeProvider.GetUtcNow(), cancellationToken)).GetValueOrDefault(invoice.Id);
            if (retry is { HasActiveJob: false }) actions.Add(RetryDeliveryAction);
            else if (permanentLinkReady && allConnectionsReady) actions.Add("DELIVER");
        }
        // Issued, delivery started, nothing sent and its job ended: "Tekrar Gönder" sends the stored link again.
        else if (invoice.Status == InvoiceStatus.MarketplacePending
            && (await InvoiceDeliveryRetryReader.LoadAsync(db, invoice.TenantId, [invoice.Id], timeProvider.GetUtcNow(), cancellationToken)).GetValueOrDefault(invoice.Id) is { HasActiveJob: false })
            actions.Add(RetryDeliveryAction);
        if (invoice.InvoiceType == "EARSIVFATURA" && invoice.Status is (InvoiceStatus.Accepted or InvoiceStatus.Completed or InvoiceStatus.AdjustmentRequired or InvoiceStatus.CancellationRejected or InvoiceStatus.CancellationPending)
            && InvoiceCancellationOutcomePolicy.CanRequest(invoice.Status, invoice.Status == InvoiceStatus.CancellationPending && await HasActiveInvoiceJobAsync(invoice.TenantId, invoice.Id, cancellationToken))
            && await WriteGates(invoice.TenantId, invoice.ProviderConnectionId, InvoicingCapabilities.InvoiceCancel, cancellationToken)) actions.Add("CANCEL");
        else if (invoice.Status == InvoiceStatus.ManualReview && await CancellationFromReviewAllowedAsync(invoice, cancellationToken)
            && await WriteGates(invoice.TenantId, invoice.ProviderConnectionId, InvoicingCapabilities.InvoiceCancel, cancellationToken)) actions.Add("CANCEL");
        if (invoice.Status == InvoiceStatus.CancellationPending && await ReadGate(invoice.TenantId, invoice.ProviderConnectionId, InvoicingCapabilities.InvoiceStatusRead, cancellationToken)) actions.Add("RECONCILE");
        return actions;
    }

    private async Task<bool> IsShopifyManualInvoiceAsync(Guid tenantId, Invoice invoice, CancellationToken cancellationToken)
    {
        if (string.Equals(invoice.SequencePurpose, ShopifyManualInvoicePolicy.TrackingSequencePurpose, StringComparison.OrdinalIgnoreCase)) return true;
        return await db.PlatformConnections.AsNoTracking().AnyAsync(connection => connection.TenantId == tenantId && connection.Id == invoice.ProviderConnectionId && connection.PlatformCode == "SHOPIFY", cancellationToken);
    }

    internal static bool AllowsStageCapabilityProbe(InvoiceStatus status, string? lastErrorCode, string? externalReference, string invoiceType, PlatformConnection? connection)
    {
        return (status == InvoiceStatus.Ready || IsSafeStageReplay(status, lastErrorCode, externalReference))
            && string.Equals(invoiceType, "EARSIVFATURA", StringComparison.Ordinal)
            && string.IsNullOrWhiteSpace(externalReference)
            && connection is not null
            && string.Equals(connection.PlatformCode, "TRENDYOL_EFATURAM", StringComparison.Ordinal)
            && string.Equals(connection.Environment, "STAGE", StringComparison.OrdinalIgnoreCase)
            && string.Equals(connection.ExternalStoreId, "Ravencia - Ravencia", StringComparison.Ordinal);
    }

    private static bool IsSafeStageReplay(InvoiceStatus status, string? lastErrorCode, string? externalReference) =>
        string.IsNullOrWhiteSpace(externalReference)
        && ((status == InvoiceStatus.ManualReview && string.Equals(lastErrorCode, "EFATURAM_TOKEN_SCOPE_MISSING", StringComparison.Ordinal))
            || (status == InvoiceStatus.Submitting && lastErrorCode is "EFATURAM_AUTHENTICATION_FAILED" or "EFATURAM_ACCESS_TOKEN_REJECTED" or "EFATURAM_INVOICE_CREATE_PRIVILEGE_MISSING"));

    internal static bool CanRetryLocalPayloadFailure(InvoiceStatus status, string? lastErrorCode, string? externalReference) =>
        status == InvoiceStatus.Rejected
        && lastErrorCode is "EFATURAM_FISCAL_PAYLOAD_INVALID" or "EFATURAM_REQUEST_REJECTED" or "EFATURAM_APPLICATION_NOT_ACTIVE"
            // B14A-04: the provider refused the request for lack of credit; resent only by the owner, under the same UUID.
            or InvoiceSubmissionOutcomePolicy.InsufficientCreditCode
        && string.IsNullOrWhiteSpace(externalReference);

    // An attempt that may have created the invoice under its UUID: its result was never read (UNKNOWN, STARTED), the owner
    // only stated the provider shows none (a statement, not a provider answer), or the provider refused it for lack of
    // credit, a 409 the documentation lists without saying whether an invoice was created (B14A-04). Such an attempt keeps
    // the invoice's UUID (no redraft, ProviderRefusedEveryAttemptAsync) and its issue date (B14A-06, InvoiceIssueDatePolicy).
    internal static readonly Expression<Func<InvoiceSubmissionAttempt, bool>> MayHaveIssued = x =>
        x.Outcome != "FAILED" || x.ErrorCode == OperatorConfirmedNoRemoteInvoiceCode || x.ErrorCode == InvoiceSubmissionOutcomePolicy.InsufficientCreditCode;

    // The e-Archive's sent date (deliveryInfo.sentAt): when the package was handed to the carrier, its first "shipped"
    // status as the reports read it (scan C-11). Without a recorded shipped status it stays the time of the package's
    // latest status, as before; no shipped time is guessed.
    internal static async Task<DateTimeOffset> FiscalSentAtAsync(AppDbContext db, Guid tenantId, Guid packageId, DateTimeOffset statusOccurredAt, CancellationToken cancellationToken) =>
        (await FiscalSentAtWithSourceAsync(db, tenantId, packageId, statusOccurredAt, cancellationToken)).At;

    // The same date, and whether it is a recorded "shipped" status (false: the latest status time stands in for it).
    internal static async Task<(DateTimeOffset At, bool Shipped)> FiscalSentAtWithSourceAsync(AppDbContext db, Guid tenantId, Guid packageId, DateTimeOffset statusOccurredAt, CancellationToken cancellationToken) =>
        await db.OrderStatusHistory.AsNoTracking()
            .Where(history => history.TenantId == tenantId && history.PackageId == packageId && history.CanonicalStatus == "SHIPPED")
            .MinAsync(history => (DateTimeOffset?)history.OccurredAt, cancellationToken) is { } shipped
            ? (shipped, true)
            : (statusOccurredAt, false);

    // B14A-09 (audit 6 Dec 2026): what the preview says when the sent date is not a recorded "shipped" status, so the
    // owner sees which time the e-Archive will carry. Invoicing before shipment stays allowed (owner's call).
    internal static string FiscalSentAtNote(ShipmentPackageStatus status, DateTimeOffset at)
    {
        var day = EfaturamTurkeyTime.Day(at).ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
        return status is ShipmentPackageStatus.New or ShipmentPackageStatus.Processing or ShipmentPackageStatus.OnHold
                or ShipmentPackageStatus.ReadyToShip or ShipmentPackageStatus.PaymentPending
            ? $"Paket henüz kargoya verilmedi; gönderim tarihi olarak paketin son durum tarihi ({day}) kullanılacak."
            : $"Paketin kargoya veriliş kaydı yok; gönderim tarihi olarak paketin son durum tarihi ({day}) kullanılacak.";
    }

    // B14A-09: a frozen e-Archive package whose sent date cannot be read.
    internal const string DeliveryPackageSnapshotInvalidCode = "INVOICE_DELIVERY_PACKAGE_SNAPSHOT_INVALID";

    internal static bool IsValidFiscalDeliveryPackage(InvoiceFiscalDeliveryPackageSnapshot? package) =>
        package is not null
        && package.StatusOccurredAt is { } sentAt
        && sentAt != default
        && TrendyolCarrierCatalog.TryResolve(package.CargoProviderExternalId, out _);

    // A consumer e-Archive carries the fixed 11111111111 identifier; every other recipient must hold a
    // TCKN or VKN whose check digits are right, otherwise the provider or the tax authority rejects it later.
    // 16 Nov 2026: a buyer of unknown kind (Hepsiburada), or a company's VKN on the snapshot while the invoice would carry
    // 11111111111 (any marketplace), stops the invoice with its own code before the identifier check.
    internal static InvoiceIssueRefusal? RecipientIdentityRefusal(string invoiceType, string customerSnapshotJson, string invoiceAddressSnapshotJson) =>
        TrendyolEFaturamCanonicalPayload.IsRecipientKindAmbiguous(customerSnapshotJson, invoiceAddressSnapshotJson) ? InvoiceIssuePolicy.RecipientKindUnknown
        : TrendyolEFaturamCanonicalPayload.SendsPlaceholderToCorporateTaxNumber(customerSnapshotJson, invoiceAddressSnapshotJson, invoiceType) ? InvoiceIssuePolicy.RecipientPlaceholderForCorporate
        : null;

    internal static bool RecipientTaxIdentityIsValid(string invoiceType, string customerSnapshotJson, string invoiceAddressSnapshotJson)
    {
        var (taxId, isCorporate) = TrendyolEFaturamCanonicalPayload.ResolveRecipientTaxIdentity(customerSnapshotJson, invoiceAddressSnapshotJson, invoiceType);
        if (invoiceType == "EARSIVFATURA" && !isCorporate) return true;
        return TurkishTaxIdentity.IsValid(taxId);
    }

    private static string SnapshotString(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "{}"
            : "{}";

    internal static InvoiceFiscalDeliveryPackageSnapshot? ReadFiscalDeliveryPackage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("FiscalDeliveryPackage", out var package)
            || package.ValueKind != JsonValueKind.Object)
            return null;

        var externalPackageId = package.TryGetProperty("ExternalPackageId", out var externalId) && externalId.ValueKind == JsonValueKind.String
            ? externalId.GetString()
            : null;
        var cargoProviderExternalId = package.TryGetProperty("CargoProviderExternalId", out var cargoProvider) && cargoProvider.ValueKind == JsonValueKind.String
            ? cargoProvider.GetString()
            : null;
        DateTimeOffset? statusOccurredAt = package.TryGetProperty("StatusOccurredAt", out var statusDate)
            && statusDate.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(statusDate.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : null;
        return new(externalPackageId, cargoProviderExternalId, statusOccurredAt);
    }

    internal static bool CanRetryPreProviderFailure(InvoiceStatus status, string? lastErrorCode, string? externalReference) =>
        string.IsNullOrWhiteSpace(externalReference)
        && (CanRetryLocalPayloadFailure(status, lastErrorCode, externalReference)
            || IsStoppedBeforeProvider(status, lastErrorCode, externalReference)
            || (status == InvoiceStatus.ManualReview && lastErrorCode is "MARKETPLACE_INVOICE_PRECHECK_FAILED" or "PLATFORM_INVOICE_STATUS_NOT_CLEAR" or OperatorConfirmedNoRemoteInvoiceCode
                // The taxpayer lookup right before the request stopped it: nothing reached the provider.
                or InvoiceIssuePolicy.EInvoiceRecipientReviewCode or InvoiceIssuePolicy.EInvoiceTaxpayerChangedCode
                // The last check before issuing found the order changed (or a line's VAT rate unknown): nothing reached
                // the provider and the invoice waits for the owner's new approval.
                or InvoiceIssuePolicy.PreIssueChangedCode or InvoiceIssuePolicy.LineVatRateUnknownCode or InvoiceIssuePolicy.OrderLineUnreadableCode
                or InvoiceIssuePolicy.EInvoiceTargetAliasUnresolvedCode or InvoiceIssuePolicy.EInvoiceTaxpayerConflictCode
                // The same last check found every unit returned or cancelled (InvoiceNoInvoiceDuePolicy): nothing was sent.
                or InvoiceNoInvoiceDuePolicy.ReturnedCode or InvoiceNoInvoiceDuePolicy.CancelledCode
                // Or found an amount it could not verify without a guess (a discount no line explains).
                or InvoiceSaleReturnPolicy.DiscountNotAllocatableCode));

    // Submit leaves an invoice in Submitting with an error code only when the provider definitely did not
    // create it: a refusal before or at the fiscal request (authorization, capability, sign-in, quota, gate).
    // Outcome-unknown answers move to UnknownResult instead, and the code is cleared while a request is in flight.
    // Only the codes below prove that: any other code (a new adapter code, a code left by a job that stopped mid-request)
    // keeps the invoice "in progress" until it is reconciled, so a possibly created invoice is never sent twice.
    internal static bool IsStoppedBeforeProvider(InvoiceStatus status, string? lastErrorCode, string? externalReference) =>
        status == InvoiceStatus.Submitting
        && string.IsNullOrWhiteSpace(externalReference)
        && lastErrorCode is not null
        && PreProviderRefusalCodes.Contains(lastErrorCode);

    // Sign-in, authorization, capability, quota and the marketplace's invoice creation switch: each is answered before
    // the provider creates anything (TrendyolEFaturamErrorMapper, InvoiceSubmissionOutcomePolicy, Submit's creation gate).
    internal static readonly IReadOnlySet<string> PreProviderRefusalCodes = new HashSet<string>(StringComparer.Ordinal)
    {
        InvoiceSubmissionOutcomePolicy.SignInUnavailableCode,
        "EFATURAM_SIGNIN_SCOPE_MISSING",
        "EFATURAM_AUTHENTICATION_FAILED",
        "EFATURAM_ACCESS_TOKEN_REJECTED",
        "EFATURAM_ACCESS_TOKEN_EXPIRED",
        "EFATURAM_ACCESS_TOKEN_NOT_ACTIVE",
        "EFATURAM_OPERATION_FORBIDDEN",
        "EFATURAM_CONFIGURATION_UNAVAILABLE",
        "EFATURAM_RATE_LIMITED",
        // D11: the gateway turned the request away (403 HTML page): it never reached E-Faturam.
        "EFATURAM_GATEWAY_BLOCKED",
        "CAPABILITY_NOT_VERIFIED",
        MarketplaceInvoiceCreationPolicy.DisabledErrorCode
    };

    internal static bool CanReconcileWithProvider(InvoiceStatus status, string? externalReference) =>
        !string.IsNullOrWhiteSpace(externalReference)
        && status is InvoiceStatus.UnknownResult or InvoiceStatus.Submitted or InvoiceStatus.MarketplacePending or InvoiceStatus.MarketplaceFailed or InvoiceStatus.CancellationPending;

    internal const string OperatorConfirmedNoRemoteInvoiceCode = "OPERATOR_CONFIRMED_NO_REMOTE_INVOICE";

    // A job of this invoice that has not ended: waiting, leased or scheduled for a retry.
    private Task<bool> HasActiveInvoiceJobAsync(Guid tenantId, Guid invoiceId, CancellationToken cancellationToken)
    {
        var needle = invoiceId.ToString();
        return db.IntegrationJobs.AsNoTracking().AnyAsync(job => job.TenantId == tenantId && job.PayloadJson.Contains(needle)
            && (job.Status == JobStatus.Pending || job.Status == JobStatus.Leased || job.Status == JobStatus.RetryScheduled), cancellationToken);
    }

    private async Task<bool> IsMarketplaceInvoiceCreationDisabledAsync(Guid tenantId, Guid orderId, CancellationToken cancellationToken)
    {
        var settings = await db.Orders.AsNoTracking()
            .Where(order => order.TenantId == tenantId && order.Id == orderId)
            .Join(db.PlatformConnections.AsNoTracking(), order => order.ConnectionId, connection => connection.Id,
                (_, connection) => new { connection.PlatformCode, connection.SettingsJson })
            .SingleOrDefaultAsync(cancellationToken);
        return settings is not null
            && ActiveIntegrationScope.IsMarketplace(settings.PlatformCode)
            && !MarketplaceInvoiceCreationPolicy.IsEnabled(settings.PlatformCode, settings.SettingsJson);
    }

    private async Task<bool> WriteGates(Guid tenantId, Guid connectionId, string capability, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        if (connection is null) return false;
        if (string.Equals(capability, InvoicingCapabilities.InvoiceDeliver, StringComparison.Ordinal))
        {
            if (!configuration.GetValue<bool>("FeatureFlags:InvoiceMarketplaceDeliveryWrites")) return false;
            if (string.Equals(connection.PlatformCode, "SHOPIFY", StringComparison.OrdinalIgnoreCase))
            {
                var evidence = await db.PlatformCapabilities.AsNoTracking()
                    .Where(item => item.TenantId == tenantId && item.ConnectionId == connectionId && item.Code == capability)
                    .ToListAsync(cancellationToken);
                if (evidence.Count != 1 || !CapabilityEvidencePolicy.IsVerifiedWriteCapability(evidence[0], connection, capability)) return false;
            }
        }
        // Hepsiburada invoice delivery is gated by the connection's external write switch like the other marketplaces; the adapter itself
        // reads the package before and after the write, so it needs no separate hand-entered capability evidence.
        if (string.Equals(connection.PlatformCode, "HEPSIBURADA", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(capability, InvoicingCapabilities.InvoiceDeliver, StringComparison.Ordinal))
        {
            var evidence = await db.PlatformCapabilities.AsNoTracking().AnyAsync(x =>
                x.TenantId == tenantId
                && x.ConnectionId == connectionId
                && x.Code == capability
                && x.SupportLevel == CapabilitySupportLevel.Supported
                && x.Environment == connection.Environment
                && x.StoreScope == connection.ExternalStoreId
                && x.VerifiedAt != null
                && x.FixtureChecksum != null,
                cancellationToken);
            if (!evidence) return false;
        }
        var enabled = ConnectionWritesEnabled(connection.SettingsJson);
        var manual = new AdapterContext(tenantId, connectionId, "runtime-gate", "runtime-gate", timeProvider.GetUtcNow());
        return IntegrationRuntimePolicy.AllowsManualWrite(connection, manual, configuration.GetValue<bool>("FeatureFlags:ExternalWrites"), enabled);
    }
    private async Task<string> DeliveryBlockedReasonAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        if (connection is null) return "Pazaryeri bağlantısı bulunamadı.";
        if (!configuration.GetValue<bool>("FeatureFlags:InvoiceMarketplaceDeliveryWrites")) return "Sunucuda pazaryerine fatura iletme anahtarı kapalı.";
        if (!configuration.GetValue<bool>("FeatureFlags:ExternalWrites")) return "Sunucudaki genel dış yazma anahtarı kapalı.";
        // A connection whose settings changed is tested again and comes back VERIFIED: it reads, but writes wait for it
        // to be activated, which the panel shows as connected; say what to do.
        if (string.Equals(connection.Status, "VERIFIED", StringComparison.OrdinalIgnoreCase))
            return $"{connection.DisplayName} bağlantısı test edildi ama etkinleştirilmedi. Entegrasyonlar sayfasında bağlantının menüsünden “Bağlantıyı Aktifleştir”i seçin.";
        if (!IntegrationRuntimePolicy.IsActive(connection)) return $"{connection.DisplayName} bağlantısı aktif değil.";
        if (!ConnectionWritesEnabled(connection.SettingsJson)) return $"{connection.DisplayName} bağlantısında dış yazma kapalı. Entegrasyonlar sayfasından dış yazma anahtarını açın.";
        return "Bu pazaryeri için fatura iletme izni doğrulanamadı.";
    }
    private async Task<bool> ReadGate(Guid tenantId, Guid connectionId, string capability, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        return connection is not null && IntegrationRuntimePolicy.AllowsManualRead(connection);
    }
    private static bool ConnectionWritesEnabled(string settings) => ConnectionSettings.ExternalWritesEnabled(settings);
    private InvoicePartySnapshot Snapshot(Invoice invoice, string role, string content, DateTimeOffset now) => new() { Id = Guid.CreateVersion7(), TenantId = invoice.TenantId, InvoiceId = invoice.Id, Role = role, ProtectedContent = _partyProtector.Protect(content), ContentHash = Hash(content), CreatedAt = now };
    private Guid Decode(string? cursor) => cursors.TryDecode(cursor, out var id) ? id : throw new ArgumentException("Cursor geçersiz veya süresi dolmuş.", nameof(cursor));
    private static bool Unapproved(string value) => value is "UNKNOWN" or "UNAPPROVED";
    private static string Status(InvoiceStatus value) => value.ToString().ToUpperInvariant();
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static long EventSequence(string sourceEventId) => long.TryParse(sourceEventId[(sourceEventId.LastIndexOf(':') + 1)..], out var value) ? value : 0;
    private static bool TryResolvePackageInvoiceLines(
        IReadOnlyList<OrderLine> sourceLines,
        IReadOnlyList<PackageLineAllocation> allocationEvents,
        Guid selectedPackageId,
        int activePackageCount,
        out List<OrderLine> invoiceLines,
        out Dictionary<Guid, decimal>? quantities,
        out string? error)
    {
        quantities = null;
        error = null;
        var remainingByLine = sourceLines.ToDictionary(line => line.Id, line => line.OrderedQuantity - line.CancelledQuantity);
        if (remainingByLine.Values.Any(remaining => remaining < 0))
        {
            invoiceLines = [];
            error = "Sipariş satırındaki iptal miktarı satın alınan adetten büyük. Paket dağılımı düzeltilmeden fatura kesilmedi.";
            return false;
        }

        var latest = allocationEvents
            .GroupBy(item => new { item.PackageId, item.OrderLineId })
            .Select(group => group.OrderByDescending(item => EventSequence(item.SourceEventId))
                .ThenByDescending(item => item.SourceEventId, StringComparer.Ordinal).First())
            .ToArray();
        if (latest.Any(item => !remainingByLine.ContainsKey(item.OrderLineId)))
        {
            invoiceLines = [];
            error = "Paket dağılımında siparişe ait olmayan ürün satırı var. Yeniden eşitlemeden fatura kesilmedi.";
            return false;
        }
        if (latest.Any(item => item.AllocatedQuantity < 0 || item.AllocatedQuantity > remainingByLine[item.OrderLineId]))
        {
            invoiceLines = [];
            error = "Paket ürün adedi kalan sipariş adediyle uyuşmuyor. Dağılım düzeltilmeden fatura kesilmedi.";
            return false;
        }
        if (latest.GroupBy(item => item.OrderLineId).Any(group => group.Sum(item => item.AllocatedQuantity) > remainingByLine[group.Key]))
        {
            invoiceLines = [];
            error = "Paketler arasındaki ürün adetleri sipariş miktarını aşıyor. Dağılım düzeltilmeden fatura kesilmedi.";
            return false;
        }

        var selectedQuantities = latest.Where(item => item.PackageId == selectedPackageId)
            .ToDictionary(item => item.OrderLineId, item => item.AllocatedQuantity);
        var selectedLines = sourceLines.Where(line => remainingByLine[line.Id] > 0 && selectedQuantities.GetValueOrDefault(line.Id) > 0).ToList();
        if (selectedLines.Count > 0)
        {
            quantities = selectedQuantities;
            invoiceLines = selectedLines;
            return true;
        }
        if (activePackageCount > 1)
        {
            invoiceLines = [];
            error = "Sipariş birden fazla pakete ayrılmış ancak seçili paketin ürün dağılımı kayıtlı değil. Tekrar eşitlemeden fatura kesilmedi.";
            return false;
        }

        invoiceLines = sourceLines.Where(line => remainingByLine[line.Id] > 0).ToList();
        if (invoiceLines.Count == 0)
        {
            error = "Seçilen pakette faturalanabilir ürün satırı bulunamadı.";
            return false;
        }
        return true;
    }

    // The latest allocation event of each package line (the one with the highest event sequence).
    internal static PackageLineAllocation[] LatestAllocations(IEnumerable<PackageLineAllocation> allocationEvents) => allocationEvents
        .GroupBy(item => new { item.PackageId, item.OrderLineId })
        .Select(group => group.OrderByDescending(item => EventSequence(item.SourceEventId))
            .ThenByDescending(item => item.SourceEventId, StringComparer.Ordinal).First()).ToArray();

    internal static bool TryResolveWholeOrderInvoiceLines(
        IReadOnlyList<OrderLine> sourceLines,
        IReadOnlyList<PackageLineAllocation> allocationEvents,
        IReadOnlyCollection<Guid> activePackageIds,
        out List<OrderLine> invoiceLines,
        out string? error)
    {
        error = null;
        var remainingByLine = sourceLines.ToDictionary(line => line.Id, line => line.OrderedQuantity - line.CancelledQuantity);
        if (remainingByLine.Values.Any(remaining => remaining < 0))
        {
            invoiceLines = [];
            error = "Sipariş satırındaki iptal miktarı satın alınan adetten büyük. Paket dağılımı düzeltilmeden fatura kesilmedi.";
            return false;
        }

        var activeIds = activePackageIds.ToHashSet();
        var latest = LatestAllocations(allocationEvents.Where(item => activeIds.Contains(item.PackageId)));
        if (latest.Any(item => !remainingByLine.ContainsKey(item.OrderLineId)
            || item.AllocatedQuantity < 0 || item.AllocatedQuantity > remainingByLine.GetValueOrDefault(item.OrderLineId)))
        {
            invoiceLines = [];
            error = "Paket ürün adetleri sipariş satırlarıyla uyuşmuyor. Dağılım düzeltilmeden fatura kesilmedi.";
            return false;
        }
        if (activeIds.Count > 1 && sourceLines.Any(line =>
            latest.Where(item => item.OrderLineId == line.Id).Sum(item => item.AllocatedQuantity) != remainingByLine[line.Id]))
        {
            invoiceLines = [];
            error = "Çok paketli siparişte paketlere dağıtılan miktarlar sipariş satırlarını tam karşılamıyor. Yeniden eşitlemeden fatura kesilmedi.";
            return false;
        }

        invoiceLines = sourceLines.Where(line => remainingByLine[line.Id] > 0).ToList();
        if (invoiceLines.Count > 0) return true;
        error = "Siparişte faturalanabilir pozitif miktarlı kalem bulunamadı.";
        return false;
    }

    private async Task<LegalEntityProfile> ProviderManagedProfile(Guid tenantId, Guid providerConnectionId, CancellationToken cancellationToken)
    {
        var existing = await db.LegalEntityProfiles.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Title == $"EFATURAM_PROVIDER:{providerConnectionId:N}", cancellationToken);
        if (existing is not null) return existing;
        var now = timeProvider.GetUtcNow(); var profile = new LegalEntityProfile { Id = Guid.CreateVersion7(), TenantId = tenantId, Title = $"EFATURAM_PROVIDER:{providerConnectionId:N}", ProtectedTaxId = _taxProtector.Protect("PROVIDER_MANAGED"), MaskedTaxId = "E-Faturam", AddressSnapshotJson = "{}", ContactSnapshotJson = "{}", Status = "ACTIVE", CreatedAt = now, UpdatedAt = now, Version = 1 };
        db.LegalEntityProfiles.Add(profile); await db.SaveChangesAsync(cancellationToken); return profile;
    }
    private async Task<InvoicePolicy> ManualPackagePolicy(Guid tenantId, Guid providerConnectionId, CancellationToken cancellationToken)
    {
        var existing = await db.InvoicePolicies.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProviderConnectionId == providerConnectionId, cancellationToken);
        if (existing is not null) return existing;
        var now = timeProvider.GetUtcNow(); var policy = new InvoicePolicy { Id = Guid.CreateVersion7(), TenantId = tenantId, ProviderConnectionId = providerConnectionId, TriggerState = "MANUAL_CONFIRMED", PackageScope = "SHIPMENT_PACKAGE", DueRule = "IMMEDIATE", RoundingRule = "LINE_HALF_AWAY_FROM_ZERO", AdjustmentRule = "REJECT_OVER_ONE_KURUS", AutoSubmit = false, CreatedAt = now, UpdatedAt = now, Version = 1 };
        db.InvoicePolicies.Add(policy); await db.SaveChangesAsync(cancellationToken); return policy;
    }
    private static ServiceResult<T> Invalid<T>(string field, string message) => ServiceResult<T>.Fail("VALIDATION_FAILED", message, 422, new Dictionary<string, string[]> { [field] = [message] });
    // The sale gates read from the order as it is now, so a draft created before a gate existed is stopped too.
    private async Task<InvoiceIssueRefusal?> SaleIssueRefusalAsync(Guid tenantId, Invoice invoice, CancellationToken cancellationToken)
    {
        var order = await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == invoice.OrderId)
            .Select(x => new { x.CustomerSnapshotJson, x.InvoiceAddressSnapshotJson, x.ConnectionId, x.StoreFrontCode }).SingleOrDefaultAsync(cancellationToken);
        if (order is null) return InvoiceIssuePolicy.Refusal(invoice.InvoiceType, invoice.Currency, MicroExportRule.Classify(null, null, null));
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == order.ConnectionId)
            .Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        if (await InvoicePreIssueCheck.HasUnreadableLinesAsync(db, tenantId, invoice.OrderId, cancellationToken))
            return InvoiceIssuePolicy.OrderLineUnreadableFor(platformCode);
        // A fully returned order is approved only with the owner's "Yine de Kes" recorded on the invoice (1 Dec 2026).
        if (invoice.SequencePurpose == "SALE" && invoice.OriginalInvoiceId is null && invoice.NoInvoiceDueAcknowledgedAt is null
            && await InvoicePreIssueCheck.IsFullyReturnedAsync(db, tenantId, invoice.OrderId, cancellationToken))
            return InvoiceIssuePolicy.OrderFullyReturned;
        var recipient = await EInvoiceRecipientResolver.ResolveAsync(invoiceProvider,
            new AdapterContext(tenantId, invoice.ProviderConnectionId, "invoice-submit-gate", $"invoice-submit-gate:{invoice.Id:N}", timeProvider.GetUtcNow().AddMinutes(1)),
            platformCode, order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson, fresh: false, cancellationToken);
        return InvoiceIssuePolicy.Refusal(invoice.InvoiceType, invoice.Currency, MicroExportRule.Classify(platformCode, order.StoreFrontCode, order.CustomerSnapshotJson), recipient);
    }

    private static ServiceResult<T> Refuse<T>(InvoiceIssueRefusal refusal) => ServiceResult<T>.Fail(refusal.Code, refusal.Message, 422);
    private static ServiceResult<T> NotFound<T>() => ServiceResult<T>.Fail("RESOURCE_NOT_FOUND", "Kayıt bulunamadı.", 404);
    private static ServiceResult<T> BuyerRejected<T>() => ServiceResult<T>.Fail(InvoiceProblemNoticePolicy.BuyerRejectedRefusalCode, InvoiceProblemNoticePolicy.BuyerRejectedRefusalMessage, 409);
    private static ServiceResult<T> Precondition<T>(long version) => ServiceResult<T>.Fail("CONCURRENCY_CONFLICT", "Kayıt siz düzenlerken başka bir işlemle güncellendi. Sayfayı yenileyip tekrar deneyin.", 412);
    private static ServiceResult<T> CapabilityUnknown<T>(string capability) => ServiceResult<T>.Fail("EXTERNAL_WRITE_NOT_ENABLED", "Bu bağlantıda dış yazma işlemi etkin değil.", 422);
}

internal sealed record InvoiceFiscalDeliveryPackageSnapshot(string? ExternalPackageId, string? CargoProviderExternalId, DateTimeOffset? StatusOccurredAt);
