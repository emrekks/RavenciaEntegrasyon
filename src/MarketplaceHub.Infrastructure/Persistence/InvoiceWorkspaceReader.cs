using System.Data;
using System.Text;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The read side of the Faturalar workspace: the page (tabs, filters, sorting, review rows), the full list, the menu
// counters and the candidate reads they share. It writes nothing.
internal sealed class InvoiceWorkspaceReader(AppDbContext db, TimeProvider timeProvider, InvoiceRecipientReads? recipientReads = null)
{
    private const int WorkspaceCandidateScanBatchSize = 100_000;

    // The menu counters of Faturalar (every open panel page asks, ~3,150 times a day on live in Nov 2026). The full scan
    // reads every candidate package with its order, invoice, delivery and return state, so its result is kept per tenant
    // while nothing it reads changed (WorkspaceSummaryStampAsync), at most WorkspaceSummaryCacheLifetime. What is kept
    // does not depend on the clock: the uninvoiced count and the delivery times of the packages still waiting for an
    // invoice, from which the due-soon count is taken at each request, so it moves with time exactly as before.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, WorkspaceSummaryCacheEntry> WorkspaceSummaryCache = new();

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> WorkspaceSummaryGates = new();

    internal static readonly TimeSpan WorkspaceSummaryCacheLifetime = TimeSpan.FromMinutes(5);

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
                    if (!string.Equals(candidate.Connection.PlatformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase)
                        && (candidate.CanCreateInvoice || candidate.InvoiceStatus is "FATURA_REDDEDILDI" or "FATURA_BELIRSIZ"))
                        hasPendingMarketplaceInvoices = true;
                }

                if (!candidate.CancelledRow || normalizedTab == InvoiceNoInvoiceDuePolicy.CancelledTab)
                {
                    shipmentStatuses.Add(candidate.Package.Status.ToString().ToUpperInvariant());
                    if (CargoCompanies.Name(candidate.Package.CargoProviderExternalId) is { } company)
                        cargoProviders.Add(company);
                }
                // The "Fatura Durumu" options are the values the current tab's rows hold under the list's other filters, so
                // every option is reachable and none returns nothing by construction; İncelenecekler lists its reasons.
                if (MatchesWorkspaceTab(candidate, normalizedTab, includeMarked: true) && platformSelected
                    && MatchesWorkspaceFilters(candidate, statusFreeRequest, searchKey, from, to))
                {
                    invoiceStatuses.Add(normalizedTab == InvoiceReviewPolicy.Tab
                        ? IsReviewMarked(candidate) ? InvoiceReviewPolicy.MarkedFilter : InvoiceReviewPolicy.Filter(WorkspaceReviewReason(candidate)!)
                        : InvoiceWorkspaceLabels.WorkspaceInvoiceDisplayStatus(candidate));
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
        var items = await new InvoiceWorkspacePageRows(db, timeProvider, recipientReads?.Provider, recipientReads?.PartyProtector).MaterializeAsync(tenantId, pageCandidates, cancellationToken);
        // HiddenCount stays in the contract at 0 (Gizlenenler removed, 1 Dec 2026).
        return new(items, filteredCount, pageNumber, pageSize, totalPages, selectedUninvoiced, selectedInvoiced, selectedDueSoon, 0, selectedTotal, hasPendingMarketplaceInvoices,
            shipmentStatuses.Order(StringComparer.Ordinal).ToArray(), cargoProviders.Order(StringComparer.OrdinalIgnoreCase).ToArray(), invoiceStatuses.Order(StringComparer.Ordinal).ToArray(),
            platformCounts)
        { ReviewCount = selectedReview, CancelledCount = selectedCancelled, ReturnsCount = selectedReturns };
    }

    // Faturalar › İncelenecekler (InvoiceReviewPolicy): the one definition of a row that needs the owner's eyes. A problem
    // state of its invoice (the six that also raise bell notices) comes first, then the three row states no notice is raised
    // for: "İncelenecek" (Shopify), "İade Edildi, Fatura Kesilmez" and "İade Belgesi Gerekli".
    internal static string? WorkspaceReviewReason(WorkspaceCandidate candidate)
    {
        // Owner's rule of 1 Dec 2026: an order that needs no sale invoice (every unit cancelled or returned, nothing issued)
        // is never a review item; it is listed in "İptal ve İade" (InvoiceNoInvoiceDuePolicy).
        if (candidate.NeedsNoInvoice) return null;
        return OwnReviewReason(candidate) ?? (candidate.ReplacedInvoiceFound ? InvoiceReviewPolicy.ReplacedInvoiceFound : null);
    }

    // The row's reason before "Eski Fatura da Kesilmiş", which any row can have as well.
    private static string? OwnReviewReason(WorkspaceCandidate candidate)
    {
        if (WorkspaceProblem(candidate) is { } problem) return InvoiceProblemNoticePolicy.StateCode(problem);
        if (candidate.InvoiceStatus == InvoiceLabelPolicy.ShopifyUnconfirmedInvoiceLabel) return InvoiceReviewPolicy.ShopifyUnconfirmed;
        if (candidate.ReturnDocument is { } note && (note.Open || candidate.Mark?.ReasonKey == ReturnDocumentKey(note.Summary))) return InvoiceReviewPolicy.ReturnDocument;
        return null;
    }

    // The situation a mark is tied to: the reason, with the invoice's code for a problem state and the note's own words for
    // "İade Belgesi Gerekli" (a new return changes the note and so the situation).
    internal static string? WorkspaceReviewKey(WorkspaceCandidate candidate)
    {
        var reason = WorkspaceReviewReason(candidate);
        if (reason is null) return null;
        // The old invoice found beside the row's own reason is another situation: a mark made for the own reason alone does not hold.
        var alsoOldInvoice = candidate.ReplacedInvoiceFound && reason != InvoiceReviewPolicy.ReplacedInvoiceFound && candidate.Invoice?.LastErrorCode != InvoiceReplacedDraftRead.FoundCode;
        var key = reason switch
        {
            InvoiceReviewPolicy.ReturnDocument => ReturnDocumentKey(candidate.ReturnDocument!.Summary),
            InvoiceReviewPolicy.ShopifyUnconfirmed or InvoiceReviewPolicy.FullyReturned or InvoiceReviewPolicy.ReplacedInvoiceFound => InvoiceReviewPolicy.ReasonKey(reason, null),
            _ => InvoiceReviewPolicy.ReasonKey(reason, candidate.Invoice?.LastErrorCode)
        };
        return alsoOldInvoice ? key + InvoiceReviewPolicy.ReplacedInvoiceKeySuffix : key;
    }

    internal static string ReturnDocumentKey(string summary) =>
        InvoiceReviewPolicy.ReasonKey(InvoiceReviewPolicy.ReturnDocument, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(InvoiceAdjustmentTracking.SameSituation(summary))))[..16]);

    // A mark holds for the occurrence it was set on (review 1 Dec 2026, O-2): the same reason key AND the same invoice (none
    // for a row reason without one). A new invoice of the package refused with the same code is a new occurrence and is
    // listed again; a new refusal of the same invoice expires its mark on the save (InvoiceProblemNotices).
    internal static bool IsReviewMarked(WorkspaceCandidate candidate) =>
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
    internal static InvoiceProblemNoticePolicy.State? WorkspaceProblem(WorkspaceCandidate candidate) =>
        candidate.Invoice is { } invoice
            ? InvoiceProblemNotices.StateOf(invoice.Status, invoice.LastErrorCode, invoice.ExternalReference, invoice.DeliveryRetryAttempts, invoice.DeliveryRetryNextAt, invoice.AttemptMayHaveIssued)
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

    // The named packages read by the list's own rules (connections, exclusions), so a mark is made for what the list shows.
    internal async Task<IReadOnlyList<WorkspaceCandidate>> ReviewCandidatesAsync(Guid tenantId, IReadOnlyCollection<Guid> packageIds, CancellationToken cancellationToken)
    {
        var connections = await ReadWorkspaceConnectionsAsync(tenantId, cancellationToken);
        if (connections.Count == 0) return [];
        return await ReadWorkspaceCandidateBatchAsync(tenantId, connections, null, timeProvider.GetUtcNow(), includeCustomerName: false, cancellationToken, packageIds);
    }

    // The rows of the named packages that İncelenecekler lists for a problem of their invoice and nobody marked as settled. A cancelled package or order is
    // never among them (MatchesWorkspaceTab): it is only in İptaller, where no mark can be made.
    internal async Task<IReadOnlyList<WorkspaceCandidate>> OpenProblemsAsync(Guid tenantId, IReadOnlyCollection<Guid> packageIds, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var connections = await ReadWorkspaceConnectionsAsync(tenantId, cancellationToken);
        if (connections.Count == 0 || packageIds.Count == 0) return [];
        return [.. (await ReadWorkspaceCandidateBatchAsync(tenantId, connections, null, now, includeCustomerName: false, cancellationToken, packageIds))
            .Where(row => !row.CancelledRow && !row.NeedsNoInvoice && WorkspaceProblem(row) is not null && !IsReviewMarked(row))];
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
        var shopifyConnectionIds = WorkspaceShopifyConnectionIds(workspaceConnections);
        var trendyolConnectionIds = WorkspaceTrendyolConnectionIds(workspaceConnections);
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
        var invoices = await ReadWorkspaceInvoicesAsync(tenantId, packageIds, orderIds, cancellationToken);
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
        var invoicesByPackage = WorkspaceInvoicesByPackage(invoices);
        var invoicesByOrder = WorkspaceInvoicesByOrder(invoices);
        // Owner's rule of 6 Nov 2026: an order whose every unit came back gets no sale invoice and leaves the lists of
        // work; a partly returned one stays, invoiced for its kept units (InvoiceSaleReturns).
        var returnStates = await InvoiceSaleReturns.StatesAsync(db, tenantId, orderIds, cancellationToken);
        // Owner's rule of 1 Dec 2026 (InvoiceNoInvoiceDuePolicy): the orders of the batch whose every line was cancelled, or
        // that keep no current package that is not cancelled. Most orders are neither, so only those are read back.
        var cancelledOrderIds = await NoInvoiceDueCancelledOrderIdsAsync(tenantId, orderIds, cancellationToken);
        // İadeler: the orders the owner moved there by hand (InvoiceReturnMove).
        var movedOrderIds = await ReadMovedOrderIdsAsync(tenantId, orderIds, cancellationToken);
        var uploadedOrderIds = await PanelUploadedInvoices.AmongAsync(db, tenantId, orderIds, workspaceConnections.Values.Any(connection => !connection.InvoiceTracked), cancellationToken);
        // İncelenecekler (InvoiceReviewPolicy): the owner's marks of these packages, and the "İade Belgesi Gerekli" notes of
        // their invoices (open, or resolved by a mark: the mark keeps the row findable while the note says the same).
        var marks = await ReadReviewMarksAsync(tenantId, packageIds, cancellationToken);
        var returnDocuments = await ReadReturnDocumentNotesAsync(tenantId, selectedInvoiceIds, cancellationToken);
        // And the orders whose set-aside draft turned up issued at E-Faturam (InvoiceReplacedDraftRead), until it reads cancelled there.
        var replacedFoundOrderIds = (await db.Invoices.AsNoTracking()
                .Where(old => old.TenantId == tenantId && orderIds.Contains(old.OrderId) && old.SequencePurpose == "REPLACED"
                    && old.Status == InvoiceStatus.ManualReview && old.LastErrorCode == InvoiceReplacedDraftRead.FoundCode)
                .Select(old => old.OrderId).ToListAsync(cancellationToken)).ToHashSet();

        return sourceRows.Select(source =>
        {
            var package = source.Package;
            var order = source.Order;
            var connection = workspaceConnections[package.ConnectionId];
            if (uploadedOrderIds.Contains(order.Id)) connection = connection with { InvoiceTracked = true };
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
            // The old invoice is issued: such an order never reads as one with nothing issued, whatever its newer record says.
            var replacedFound = replacedFoundOrderIds.Contains(order.Id);
            if (replacedFound) orderClass = orderClass with { NothingIssued = false };
            var invoiceStatus = orderClass.OrderCancelled && orderClass.NothingIssued ? InvoiceNoInvoiceDuePolicy.CancelledLabel
                // The store's "Fatura Takibi" is decided here once: the tabs, badges, counts, due dates and filters below all read this label.
                : InvoiceLabelPolicy.ForTracking(InvoiceWorkspaceLabels.WorkspaceInvoiceStatus(package, order, invoice, connection), invoice is not null || replacedFound, connection.InvoiceTracked);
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
                includeCustomerName ? InvoiceWorkspaceLabels.InvoiceWorkspaceCustomerName(order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson, order.ShipmentAddressSnapshotJson) : string.Empty,
                connection.InvoiceCreationEnabled,
                returnState,
                marks.GetValueOrDefault(package.Id),
                invoice is null ? null : returnDocuments.GetValueOrDefault(invoice.Id),
                orderClass,
                package.Status == ShipmentPackageStatus.Cancelled || !DashboardMetricPolicy.IsInvoiceEligibleOrder(order.DerivedStatus),
                replacedFound);
        }).ToList();
    }

    private static Dictionary<Guid, WorkspaceInvoiceProjection> WorkspaceInvoicesByPackage(List<WorkspaceInvoiceProjection> invoices)
    {
        var invoicesByPackage = invoices.Where(invoice => invoice.PackageId.HasValue)
            .GroupBy(invoice => invoice.PackageId!.Value)
            .ToDictionary(group => group.Key, group => group.First());
        return invoicesByPackage;
    }

    private static Dictionary<Guid, WorkspaceInvoiceProjection> WorkspaceInvoicesByOrder(List<WorkspaceInvoiceProjection> invoices)
    {
        var invoicesByOrder = invoices.Where(invoice => !invoice.PackageId.HasValue)
            .GroupBy(invoice => invoice.OrderId)
            .ToDictionary(group => group.Key, group => group.First());
        return invoicesByOrder;
    }

    private static Guid[] WorkspaceShopifyConnectionIds(IReadOnlyDictionary<Guid, WorkspaceConnectionProjection> workspaceConnections)
    {
        var shopifyConnectionIds = workspaceConnections.Values
            .Where(connection => string.Equals(connection.PlatformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase))
            .Select(connection => connection.Id)
            .ToArray();
        return shopifyConnectionIds;
    }

    private static Guid[] WorkspaceTrendyolConnectionIds(IReadOnlyDictionary<Guid, WorkspaceConnectionProjection> workspaceConnections)
    {
        var trendyolConnectionIds = workspaceConnections.Values
            .Where(connection => string.Equals(connection.PlatformCode, PlatformCodes.Trendyol, StringComparison.OrdinalIgnoreCase))
            .Select(connection => connection.Id)
            .ToArray();
        return trendyolConnectionIds;
    }

    // The live sale invoices of the batch's packages, or of their orders when an invoice names no package, newest first.
    private async Task<List<WorkspaceInvoiceProjection>> ReadWorkspaceInvoicesAsync(Guid tenantId, Guid[] packageIds, Guid[] orderIds, CancellationToken cancellationToken)
    {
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
                invoice.InvoiceType,
                db.InvoiceSubmissionAttempts.Where(InvoiceBillingRules.MayHaveIssued).Any(attempt => attempt.TenantId == tenantId && attempt.InvoiceId == invoice.Id)))
            .ToListAsync(cancellationToken);
        return invoices;
    }

    private async Task<HashSet<Guid>> ReadMovedOrderIdsAsync(Guid tenantId, Guid[] orderIds, CancellationToken cancellationToken)
    {
        var movedOrderIds = (await db.InvoiceReturnMoves.AsNoTracking()
                .Where(move => move.TenantId == tenantId && orderIds.Contains(move.OrderId)).Select(move => move.OrderId).ToListAsync(cancellationToken))
            .ToHashSet();
        return movedOrderIds;
    }

    private async Task<Dictionary<Guid, InvoiceReviewMark>> ReadReviewMarksAsync(Guid tenantId, Guid[] packageIds, CancellationToken cancellationToken)
    {
        var marks = (await db.InvoiceReviewMarks.AsNoTracking()
                .Where(mark => mark.TenantId == tenantId && packageIds.Contains(mark.PackageId))
                .ToListAsync(cancellationToken))
            .ToDictionary(mark => mark.PackageId);
        return marks;
    }

    private async Task<Dictionary<Guid, ReturnDocumentNote>> ReadReturnDocumentNotesAsync(Guid tenantId, Guid[] selectedInvoiceIds, CancellationToken cancellationToken)
    {
        var returnDocumentKeys = selectedInvoiceIds.ToDictionary(InvoiceAdjustmentTracking.ReturnDocumentIssueKey, id => id);
        var returnDocumentKeyList = returnDocumentKeys.Keys.ToArray();
        var returnDocuments = returnDocumentKeyList.Length == 0
            ? new Dictionary<Guid, ReturnDocumentNote>()
            : (await db.OperationalIssues.AsNoTracking()
                    .Where(issue => issue.TenantId == tenantId && returnDocumentKeyList.Contains(issue.DedupeKey))
                    .Select(issue => new { issue.DedupeKey, issue.Summary, issue.Status })
                    .ToListAsync(cancellationToken))
                .ToDictionary(issue => returnDocumentKeys[issue.DedupeKey], issue => new ReturnDocumentNote(issue.Summary, issue.Status != IssueStatus.Resolved));
        return returnDocuments;
    }

    // The orders (of the given ones) InvoiceNoInvoiceDuePolicy calls cancelled from their lines and packages.
    private Task<HashSet<Guid>> NoInvoiceDueCancelledOrderIdsAsync(Guid tenantId, Guid[] orderIds, CancellationToken cancellationToken) =>
        InvoiceNoInvoiceDueReader.CancelledOrderIdsAsync(db, tenantId, orderIds, cancellationToken);

    // InvoiceNoInvoiceDuePolicy's "cancelled" from the order's lines and packages (its status is checked by the caller).
    internal async Task<bool> NoInvoiceDueCancelledAsync(Guid tenantId, Guid orderId, CancellationToken cancellationToken) =>
        (await NoInvoiceDueCancelledOrderIdsAsync(tenantId, [orderId], cancellationToken)).Contains(orderId);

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
            invoice is not null && InvoiceProblemNotices.ProvenNotIssued(invoice.Status, invoice.LastErrorCode, invoice.ExternalReference), marketplaceHolds,
            mayStillExist: invoice is not null && InvoiceProblemNotices.MayStillExist(invoice.LastErrorCode, invoice.ExternalReference, invoice.AttemptMayHaveIssued));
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
                connection.Environment,
                MarketplaceInvoiceTrackingPolicy.IsTracked(connection.PlatformCode, connection.SettingsJson)));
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
            "INVOICED" => !candidate.OrderClass.OrderCancelled && candidate.InvoiceStatus != InvoiceLabelPolicy.OutsidePanelLabel
                && !IsWorkspaceInvoiceUninvoiced(candidate.InvoiceStatus, candidate.CanCreateInvoice, HeldOutsidePanel(candidate)),
            "DUE_SOON" => candidate.IsDueSoon && !candidate.OrderClass.MovedToReturns,
            InvoiceReviewPolicy.Tab => includeMarked ? WorkspaceReviewReason(candidate) is not null : IsWorkspaceReview(candidate),
            _ => !candidate.OrderClass.OrderCancelled && !candidate.OrderClass.MovedToReturns
                && IsWorkspaceInvoiceUninvoiced(candidate.InvoiceStatus, candidate.CanCreateInvoice, HeldOutsidePanel(candidate))
        };

    // The marketplace observed the invoice; or the store's "Fatura Takibi" is off and only the order's own data names one (n11's invoice
    // link): with tracking on that waits for a check among the uninvoiced (IsWorkspaceInvoiceUninvoiced), with it off nothing waits.
    private static bool HeldOutsidePanel(WorkspaceCandidate candidate) =>
        HasMarketplaceInvoiceObservation(candidate)
        || !candidate.Connection.InvoiceTracked && candidate.Invoice is null && candidate.InvoiceStatus == "FATURA_KONTROLDE";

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
        // A cargo company (CargoCompanies) matches every name its packages were stored under.
        var cargoMatch = string.IsNullOrWhiteSpace(request.CargoProviderName) || request.CargoProviderName == "ALL"
            || CargoCompanies.Is(candidate.Package.CargoProviderExternalId, request.CargoProviderName);
        var invoiceStatus = request.InvoiceStatus?.Trim();
        var invoiceMatch = string.IsNullOrWhiteSpace(invoiceStatus) || invoiceStatus == "ALL"
            || (invoiceStatus == InvoiceReviewPolicy.MarkedFilter
                ? IsReviewMarked(candidate)
                : invoiceStatus.StartsWith(InvoiceNoInvoiceDuePolicy.ReturnChipFilterPrefix, StringComparison.Ordinal)
                    ? candidate.OrderClass.ReturnChip is { } rowChip && InvoiceNoInvoiceDuePolicy.ReturnChipFilter(rowChip) == invoiceStatus
                : invoiceStatus.StartsWith(InvoiceReviewPolicy.FilterPrefix, StringComparison.Ordinal)
                    ? IsWorkspaceReview(candidate) && InvoiceReviewPolicy.Filter(WorkspaceReviewReason(candidate)!) == invoiceStatus
                    : string.Equals(InvoiceWorkspaceLabels.WorkspaceInvoiceDisplayStatus(candidate), invoiceStatus, StringComparison.OrdinalIgnoreCase));
        var actionMatch = InvoiceWorkspaceLabels.WorkspaceMatchesInvoiceAction(candidate, request.InvoiceAction, request.ProviderHasCredential);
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
    internal static bool HasMarketplaceInvoiceObservation(WorkspaceCandidate candidate) =>
        InvoiceLabelPolicy.ManualInvoiceLabel(candidate.Package.ManualInvoiceStatus) is { } manual
            ? manual == "FATURA_KONTROLDE"
            : candidate.Package.MarketplaceInvoiceStatus is MarketplaceInvoiceStatus.Invoiced or MarketplaceInvoiceStatus.Received;

    internal static bool MatchesWorkspacePlatformFilter(IReadOnlyList<string>? platformCodes, string candidatePlatformCode) =>
        platformCodes is null || platformCodes.Count == 0 || platformCodes.Any(platform =>
            string.Equals(platform?.Trim(), candidatePlatformCode, StringComparison.OrdinalIgnoreCase));

    internal static decimal KeptAmount(decimal amount, decimal? keptShare) =>
        keptShare is { } share and >= 0 and < 1 ? MoneyRounding.Round(amount * share) : amount;

    private static InvoiceWorkspacePageView EmptyWorkspacePage(int pageNumber, int pageSize) =>
        new([], 0, pageNumber, pageSize, 1, 0, 0, 0, 0, 0, false, [], [], []);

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
        var linesByOrder = lines.GroupBy(x => x.OrderId).ToDictionary(x => x.Key, x => x.InLineOrder().ToList());
        var now = timeProvider.GetUtcNow();
        var uploadedOrderIds = await PanelUploadedInvoices.AmongAsync(db, tenantId, orderIds, connections.Values, cancellationToken);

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
            var invoiceStatus = InvoiceLabelPolicy.ForTracking(
                InvoiceLabelPolicy.PackageInvoiceLabel(package, invoice, order.CustomerSnapshotJson, [package.RawStatus], connection?.PlatformCode, deliveryConfirmed),
                invoice is not null || uploadedOrderIds.Contains(order.Id), InvoiceLabelPolicy.IsTracked(connection));
            if (!DashboardMetricPolicy.IsInvoiceEligiblePackage(package.Status)
                || !DashboardMetricPolicy.IsInvoiceEligibleOrder(order.DerivedStatus)) return null;
            var deliveredAt = package.Status == ShipmentPackageStatus.Delivered ? package.StatusOccurredAt : (DateTimeOffset?)null;
            var dueAt = deliveredAt?.AddDays(7);
            var dueSoon = InvoiceLabelPolicy.IsAwaitingInvoiceLabel(invoiceStatus) && deliveredAt is not null && now >= deliveredAt.Value.AddDays(DashboardMetricPolicy.InvoiceReminderStartDays);
            var image = orderLines.Select(line => InvoiceWorkspaceLabels.WorkspaceLineImage(catalog, line)).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
            var customerName = InvoiceWorkspaceLabels.InvoiceWorkspaceCustomerName(order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson, order.ShipmentAddressSnapshotJson);
            var workspaceLines = orderLines.Select(line => new InvoiceWorkspaceLineView(line.Sku, line.Barcode, line.TitleSnapshot, OrderLinePresentationPolicy.ActiveQuantity(line.OrderedQuantity, line.CancelledQuantity),
                line.UnitPrice, line.VatRate, InvoiceWorkspaceLabels.WorkspaceLineImage(catalog, line))).ToList();
            var deliveryState = currentDeliveryState;
            var deliveryAttempt = invoice is null
                ? null
                : deliveryAttempts.Where(x => x.InvoiceId == invoice.Id && x.PackageId == package.Id).OrderByDescending(x => x.AttemptNumber).FirstOrDefault();
            var invoiceReadIssue = invoiceReadIssues.GetValueOrDefault($"trendyol-invoice-package-read:{package.ConnectionId}:{package.Id}")
                ?? invoiceReadIssues.GetValueOrDefault($"order-invoice-reconciliation:{order.ConnectionId}:{order.ExternalOrderId}");
            if (invoiceReadIssue is not null && !InvoiceWorkspaceReadIssuePolicy.ShouldDisplay(invoiceReadIssue.Code))
                invoiceReadIssue = null;
            return new InvoiceWorkspaceItemView(order.Id, package.Id, order.OrderNumber, customerName, order.OrderedAt, package.Status.ToString().ToUpperInvariant(), deliveredAt, dueAt, dueSoon,
                order.Currency, package.NetAmount > 0 ? package.NetAmount : order.NetAmount, orderLines.Count, image, package.CargoProviderExternalId, package.CargoTrackingNumber, invoice?.Id, invoiceStatus,
                InvoiceWorkspaceLabels.ResolveInvoiceNumber(invoice?.InvoiceNumber, package.MarketplaceInvoiceNumber), InvoiceLabelPolicy.IsAwaitingInvoiceLabel(invoiceStatus),
                order.ShipmentAddressSnapshotJson, order.InvoiceAddressSnapshotJson, workspaceLines, invoice?.LastErrorCode, deliveryState?.Status ?? deliveryAttempt?.Status,
                deliveryState?.ExternalReference ?? deliveryAttempt?.ExternalReference, invoice is not null && invoiceDocumentIds.Contains(invoice.Id), connection?.PlatformCode ?? PlatformCodes.Trendyol,
                connection?.DisplayName ?? "Trendyol", connection is not null && MarketplaceInvoiceCreationPolicy.IsEnabled(connection.PlatformCode, connection.SettingsJson), invoiceReadIssue?.Code,
                invoiceReadIssue?.Summary, connection?.Environment ?? "UNKNOWN", package.MarketplaceInvoiceUrl, ManualInvoiceStatus: InvoiceLabelPolicy.HandSetInvoiceStatus(package.ManualInvoiceStatus),
                InvoiceType: invoice?.InvoiceType);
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
            "billing.invoice_return_moves", "billing.manual_order_invoice_documents", "iam.tenant_settings", "integration.platform_connections"
        ];
        var stamps = await db.Database.SqlQuery<string>($"""
            SELECT concat_ws('|',
                (SELECT count(*) || ':' || coalesce(max("UpdatedAt")::text, '') || ':' || coalesce(sum("Version"), 0) FROM sales.shipment_packages WHERE "TenantId" = {tenantId}),
                (SELECT count(*) || ':' || coalesce(max("UpdatedAt")::text, '') || ':' || coalesce(sum("Version"), 0) FROM sales.orders WHERE "TenantId" = {tenantId}),
                (SELECT count(*) || ':' || coalesce(max("UpdatedAt")::text, '') FROM sales.return_claims WHERE "TenantId" = {tenantId}),
                (SELECT count(*) || ':' || coalesce(max("UpdatedAt")::text, '') || ':' || coalesce(sum("Version"), 0) FROM billing.invoices WHERE "TenantId" = {tenantId}),
                (SELECT count(*) || ':' || coalesce(max("UpdatedAt")::text, '') || ':' || coalesce(sum("Version"), 0) FROM billing.marketplace_delivery_states WHERE "TenantId" = {tenantId}),
                (SELECT count(*) || ':' || coalesce(max("MovedAt")::text, '') FROM billing.invoice_return_moves WHERE "TenantId" = {tenantId}),
                (SELECT count(*) || ':' || coalesce(sum("Version"), 0) FROM billing.manual_order_invoice_documents WHERE "TenantId" = {tenantId}),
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

    // Faturalar › İadeler › Sıralama "En Yeni / En Eski İade Onayları" (owner, 9 Dec 2026: "İade onay tarihine göre diye de
    // seçenek olsun"). A row's date is its order's latest return approval: of the order's approved or completed claims, the
    // latest ReturnClaim.ApprovedAt, the date the Returns page sorts its "En Yeni Onay" by (ReturnCardColumns.ApprovedAt: the
    // claim's last successful approval, else its last change). An order without one (no claim approved, or none known) has no
    // date and comes last in either direction; no date is made up for it.
    internal const string ReturnApprovedDescSort = "RETURN_APPROVED_DESC";
    internal const string ReturnApprovedAscSort = "RETURN_APPROVED_ASC";

    // The sorted pool of the workspace page: the return approval sorts read the approvals of the pool's orders, every other
    // sort is OrderWorkspaceCandidates.
    private async Task<IEnumerable<WorkspaceCandidate>> OrderWorkspacePoolAsync(Guid tenantId, List<WorkspaceCandidate> pool, string sort, CancellationToken cancellationToken)
    {
        if (sort is not (ReturnApprovedDescSort or ReturnApprovedAscSort)) return OrderWorkspaceCandidates(pool, sort);
        var approvals = await LatestReturnApprovalsAsync(tenantId, pool.Select(candidate => candidate.Order.Id).Distinct().ToArray(), cancellationToken);
        DateTimeOffset? Approval(WorkspaceCandidate candidate) => approvals.TryGetValue(candidate.Order.Id, out var at) ? at : null;
        var withDateFirst = pool.OrderBy(candidate => Approval(candidate) is null);
        // Ties (the packages of one order, or the same instant) fall back to the package id, as every other sort.
        return (sort == ReturnApprovedDescSort ? withDateFirst.ThenByDescending(Approval) : withDateFirst.ThenBy(Approval))
            .ThenBy(candidate => candidate.Package.Id);
    }

    // The latest return approval of each order that has one. The claim's ApprovedAt is filled on every save of the claim;
    // a claim whose card columns are not filled yet (TabGroup null) is dated as the Returns page dates it then
    // (ReturnQueryService.ReturnSortKeys). Live, 9 Dec 2026: 357 claims, a 0.4 ms read without an order index.
    private async Task<Dictionary<Guid, DateTimeOffset>> LatestReturnApprovalsAsync(Guid tenantId, Guid[] orderIds, CancellationToken cancellationToken)
    {
        if (orderIds.Length == 0) return [];
        var rows = await db.ReturnClaims.AsNoTracking()
            // ApprovedAt also dates an exchange made (a rejected claim); this sort takes only approved and completed claims.
            .Where(claim => claim.TenantId == tenantId && orderIds.Contains(claim.OrderId) && (claim.Status == ReturnClaimStatus.Approved || claim.Status == ReturnClaimStatus.Completed))
            .Select(claim => new
            {
                claim.OrderId,
                ApprovedAt = claim.TabGroup != null
                    ? claim.ApprovedAt
                    : claim.Status == ReturnClaimStatus.Approved || claim.Status == ReturnClaimStatus.Completed
                        ? db.ReturnDecisions.Where(decision => decision.TenantId == tenantId && decision.ClaimId == claim.Id && decision.Action == "APPROVE" && decision.Status == "SUCCEEDED")
                            .Max(decision => decision.CompletedAt) ?? claim.LastRemoteModifiedAt
                        : null
            })
            .Where(row => row.ApprovedAt != null)
            .ToListAsync(cancellationToken);
        return rows.GroupBy(row => row.OrderId).ToDictionary(group => group.Key, group => group.Max(row => row.ApprovedAt!.Value));
    }
}
