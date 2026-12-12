using System.Data;
using System.Text;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class InvoicingBillingService
{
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
    internal static string? WorkspaceReviewReason(WorkspaceCandidate candidate)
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
    internal static string? WorkspaceReviewKey(WorkspaceCandidate candidate)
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
    internal static InvoiceProblemNoticePolicy.State? WorkspaceProblem(WorkspaceCandidate candidate) =>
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

    // The named packages read by the list's own rules (connections, exclusions), so a mark is made for what the list shows.
    private async Task<IReadOnlyList<WorkspaceCandidate>> ReviewCandidatesAsync(Guid tenantId, IReadOnlyCollection<Guid> packageIds, CancellationToken cancellationToken)
    {
        var connections = await ReadWorkspaceConnectionsAsync(tenantId, cancellationToken);
        if (connections.Count == 0) return [];
        return await ReadWorkspaceCandidateBatchAsync(tenantId, connections, null, timeProvider.GetUtcNow(), includeCustomerName: false, cancellationToken, packageIds);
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
            .Where(connection => string.Equals(connection.PlatformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase))
            .Select(connection => connection.Id)
            .ToArray();
        var trendyolConnectionIds = workspaceConnections.Values
            .Where(connection => string.Equals(connection.PlatformCode, PlatformCodes.Trendyol, StringComparison.OrdinalIgnoreCase))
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
            var invoiceStatus = orderClass.OrderCancelled && orderClass.NothingIssued ? InvoiceNoInvoiceDuePolicy.CancelledLabel : InvoiceWorkspaceLabels.WorkspaceInvoiceStatus(package, order, invoice, connection);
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
                package.Status == ShipmentPackageStatus.Cancelled || !DashboardMetricPolicy.IsInvoiceEligibleOrder(order.DerivedStatus));
        }).ToList();
    }
}
