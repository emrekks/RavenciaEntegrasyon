using System.Data;
using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class InvoicingBillingService
{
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
                    canResend: !string.Equals(candidate.Connection.PlatformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase) && candidate.Invoice is not null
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
}
