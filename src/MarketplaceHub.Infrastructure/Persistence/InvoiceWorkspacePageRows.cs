using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using static MarketplaceHub.Infrastructure.Persistence.InvoiceWorkspaceReader;

namespace MarketplaceHub.Infrastructure.Persistence;

// The rows of one page of the Faturalar workspace: what the page's candidates (InvoiceWorkspaceReader picks and orders them)
// need beyond their own projection is read once for the whole page, then each candidate becomes its row. It writes nothing.
// invoiceProvider: only for the answers earlier taxpayer lookups left (IInvoiceProviderPort.CachedTaxpayer, the rows' "Fatura
// Alıcısı"); the provider is never asked. Without it a buyer who needs a lookup shows the type as open.
// partyProtector: reads the receiver an issued invoice froze ("Faturadaki Alıcı"); without it such a row shows no recipient.
internal sealed class InvoiceWorkspacePageRows(AppDbContext db, TimeProvider timeProvider, IInvoiceProviderPort? invoiceProvider = null,
    IDataProtector? partyProtector = null)
{
    private sealed record OrderSnapshot(Guid Id, Guid ConnectionId, string ExternalOrderId, string OrderNumber, DateTimeOffset OrderedAt, string Currency, decimal NetAmount,
        string CustomerSnapshotJson, string InvoiceAddressSnapshotJson, string ShipmentAddressSnapshotJson, string? BuyerType);

    private sealed record PackageDetail(Guid Id, string ExternalPackageId, decimal NetAmount, string? CargoTrackingNumber, string? MarketplaceInvoiceNumber, string? MarketplaceInvoiceUrl);

    private sealed record ManualDocument(Guid Id, Guid OrderId, string DocumentType, string DocumentUrl, string? InvoiceNumber, DateTimeOffset? IssuedAt);

    private sealed record ManualDeliveryState(Guid DocumentId, Guid PackageId, string Status, string? ErrorCode, DateTimeOffset UpdatedAt);

    private sealed record DeliveryState(Guid InvoiceId, Guid? PackageId, string Status, string? ExternalReference, DateTimeOffset UpdatedAt, string ExternalIdempotencyKey, string? InvoiceLink);

    private sealed record DeliveryAttempt(Guid InvoiceId, Guid? PackageId, string Status, string? ExternalReference, int AttemptNumber);

    // Everything the rows of one page read, loaded once for the page.
    private sealed record PageSources(
        Dictionary<Guid, OrderSnapshot> OrderSnapshots,
        Dictionary<Guid, PackageDetail> PackageDetails,
        Dictionary<Guid, IReadOnlyList<MarketplaceInvoiceReferenceHistoryView>> PreviousPlatformReferencesByPackage,
        OrderLineCatalog Catalog,
        Dictionary<Guid, List<OrderLine>> LinesByOrder,
        HashSet<Guid> InvoiceDocumentIds,
        Dictionary<Guid, string> DeliveredLinks,
        List<ManualDocument> ManualInvoiceDocuments,
        List<ManualDeliveryState> ManualInvoiceDeliveryStates,
        List<DeliveryState> DeliveryStates,
        List<DeliveryAttempt> DeliveryAttempts,
        Dictionary<string, (string Code, string Summary)> InvoiceReadIssues,
        IReadOnlyDictionary<Guid, InvoiceDeliveryRetryReader.Entry> DeliveryRetries,
        IReadOnlyDictionary<Guid, string> ReturnDocumentNotes,
        IReadOnlyDictionary<Guid, (decimal WithoutCancelled, decimal WithReturns, bool CancelUnverifiable, bool ReturnUnverifiable)> KeptShares,
        HashSet<Guid> InvoicesBeingRead);

    public async Task<IReadOnlyList<InvoiceWorkspaceItemView>> MaterializeAsync(Guid tenantId, IReadOnlyList<WorkspaceCandidate> candidates, CancellationToken cancellationToken)
    {
        if (candidates.Count == 0) return [];
        var sources = await LoadSourcesAsync(tenantId, candidates, cancellationToken);
        var cachedTaxpayer = await CachedTaxpayerAsync(tenantId, cancellationToken);
        var recipients = new RecipientSources(cachedTaxpayer, await FrozenReceiversAsync(tenantId, candidates, cancellationToken));
        return candidates.Select(candidate => Row(candidate, sources, recipients)).ToList();
    }

    // What the rows' "Fatura Alıcısı" reads besides the order: the cached taxpayer answers and the receivers issued invoices froze.
    private sealed record RecipientSources(Func<string, string, EInvoiceTaxpayerLookup?>? CachedTaxpayer, IReadOnlyDictionary<Guid, string> FrozenReceivers);

    // An invoice already issued or past redrafting: the receiver its draft froze (RECEIVER), unprotected as the submission
    // reads it. One that cannot be read is left out (the row then shows no recipient, never the order's).
    private async Task<IReadOnlyDictionary<Guid, string>> FrozenReceiversAsync(Guid tenantId, IReadOnlyList<WorkspaceCandidate> candidates, CancellationToken cancellationToken)
    {
        var issued = candidates.Where(candidate => candidate.Invoice is { } invoice && IsIssued(invoice)).Select(candidate => candidate.Invoice!.Id).Distinct().ToArray();
        if (partyProtector is not { } protector || issued.Length == 0) return new Dictionary<Guid, string>();
        var snapshots = await db.InvoicePartySnapshots.AsNoTracking()
            .Where(snapshot => snapshot.TenantId == tenantId && issued.Contains(snapshot.InvoiceId) && snapshot.Role == "RECEIVER")
            .Select(snapshot => new { snapshot.InvoiceId, snapshot.ProtectedContent }).ToListAsync(cancellationToken);
        var receivers = new Dictionary<Guid, string>();
        foreach (var snapshot in snapshots)
        {
            try { receivers[snapshot.InvoiceId] = protector.Unprotect(snapshot.ProtectedContent); }
            catch (System.Security.Cryptography.CryptographicException) { }
        }
        return receivers;
    }

    // The invoice can no longer be drafted again from the order as it is now (InvoiceDeliveryPolicies.TakesNewApproval), as the preview reads it.
    private static bool IsIssued(WorkspaceInvoiceProjection invoice) =>
        !InvoiceDeliveryPolicies.TakesNewApproval(invoice.Status, invoice.LastErrorCode, invoice.ExternalReference);

    // The answers the preview's taxpayer lookups left (the cache is kept per E-Faturam connection, so any other connection has
    // none), from the working connections in the row's environment: the one the preview of that row uses. With two such
    // E-Faturam connections whose answers differ there is no answer ("Sorgulanmadı"), never a pick between them. Null without a provider.
    private async Task<Func<string, string, EInvoiceTaxpayerLookup?>?> CachedTaxpayerAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        if (invoiceProvider is not { } provider) return null;
        var connections = await db.PlatformConnections.AsNoTracking()
            .Where(connection => connection.TenantId == tenantId && (connection.Status == ConnectionStatus.Active || connection.Status == ConnectionStatus.Verified))
            .OrderBy(connection => connection.Id).Select(connection => new { connection.Id, connection.Environment }).ToListAsync(cancellationToken);
        return (taxId, environment) =>
        {
            var answers = connections.Where(connection => string.Equals(connection.Environment, environment, StringComparison.OrdinalIgnoreCase))
                .Select(connection => provider.CachedTaxpayer(connection.Id, taxId)).OfType<EInvoiceTaxpayerLookup>().ToList();
            return answers.Count > 0 && answers.All(answer => SameAnswer(answer, answers[0])) ? answers[0] : null;
        };
    }

    private static bool SameAnswer(EInvoiceTaxpayerLookup first, EInvoiceTaxpayerLookup second) =>
        first.State == second.State && first.NotListed == second.NotListed && first.Title == second.Title
        && first.InvoiceAliases.Select(alias => alias.Alias).Order(StringComparer.Ordinal).SequenceEqual(second.InvoiceAliases.Select(alias => alias.Alias).Order(StringComparer.Ordinal));

    // The page's reads, in the order they have always run: the orders' lines and snapshots, the packages, the earlier
    // marketplace references, the catalogue of the lines, the invoices' documents and links, the manual documents and their
    // deliveries, the delivery states and attempts, the open read issues, the delivery retries, the return notes, the kept shares.
    private async Task<PageSources> LoadSourcesAsync(Guid tenantId, IReadOnlyList<WorkspaceCandidate> candidates, CancellationToken cancellationToken)
    {
        var orderIds = candidates.Select(candidate => candidate.Order.Id).Distinct().ToArray();
        var packageIds = candidates.Select(candidate => candidate.Package.Id).ToArray();
        var lines = await db.OrderLines.AsNoTracking()
            .Where(line => line.TenantId == tenantId && orderIds.Contains(line.OrderId))
            .ToListAsync(cancellationToken);
        var orderSnapshots = await db.Orders.AsNoTracking()
            .Where(order => order.TenantId == tenantId && orderIds.Contains(order.Id))
            .Select(order => new OrderSnapshot(
                order.Id,
                order.ConnectionId,
                order.ExternalOrderId,
                order.OrderNumber,
                order.OrderedAt,
                order.Currency,
                order.NetAmount,
                order.CustomerSnapshotJson,
                order.InvoiceAddressSnapshotJson,
                order.ShipmentAddressSnapshotJson,
                order.BuyerType))
            .ToDictionaryAsync(order => order.Id, cancellationToken);
        var packageDetails = await db.ShipmentPackages.AsNoTracking()
            .Where(package => package.TenantId == tenantId && packageIds.Contains(package.Id))
            .Select(package => new PackageDetail(package.Id, package.ExternalPackageId, package.NetAmount, package.CargoTrackingNumber, package.MarketplaceInvoiceNumber, package.MarketplaceInvoiceUrl))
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
        var linesByOrder = lines.GroupBy(line => line.OrderId).ToDictionary(group => group.Key, group => group.InLineOrder().ToList());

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
            .Select(document => new ManualDocument(document.Id, document.OrderId, document.DocumentType, document.DocumentUrl, document.InvoiceNumber, document.IssuedAt))
            .ToListAsync(cancellationToken);
        var manualInvoiceDocumentIds = manualInvoiceDocuments.Select(document => document.Id).ToArray();
        var manualInvoiceDeliveryStates = manualInvoiceDocumentIds.Length == 0
            ? []
            : await db.ManualOrderInvoiceDeliveryStates.AsNoTracking()
                .Where(state => state.TenantId == tenantId && manualInvoiceDocumentIds.Contains(state.DocumentId) && packageIds.Contains(state.PackageId))
                .Select(state => new ManualDeliveryState(state.DocumentId, state.PackageId, state.Status, state.ErrorCode, state.UpdatedAt))
                .ToListAsync(cancellationToken);
        var deliveryStates = invoiceIds.Length == 0
            ? []
            : await db.MarketplaceDeliveryStates.AsNoTracking()
                .Where(state => state.TenantId == tenantId && invoiceIds.Contains(state.InvoiceId))
                .Select(state => new DeliveryState(state.InvoiceId, state.PackageId, state.Status, state.ExternalReference, state.UpdatedAt, state.ExternalIdempotencyKey, state.InvoiceLink))
                .ToListAsync(cancellationToken);
        var deliveryAttempts = invoiceIds.Length == 0
            ? []
            : await db.MarketplaceDeliveries.AsNoTracking()
                .Where(attempt => attempt.TenantId == tenantId && invoiceIds.Contains(attempt.InvoiceId))
                .Select(attempt => new DeliveryAttempt(attempt.InvoiceId, attempt.PackageId, attempt.Status, attempt.ExternalReference, attempt.AttemptNumber))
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
        return new(orderSnapshots, packageDetails, previousPlatformReferencesByPackage, catalog, linesByOrder, invoiceDocumentIds, deliveredLinks, manualInvoiceDocuments,
            manualInvoiceDeliveryStates, deliveryStates, deliveryAttempts, invoiceReadIssues, deliveryRetries, returnDocumentNotes, keptShares,
            await BeingReadAsync(tenantId, candidates, cancellationToken));
    }

    // The page's invoices whose interrupted submission is being read by its UUID (InvoiceSubmissionOutcomePolicy.IsBeingRead): asked only
    // when a row has such a submission.
    private async Task<HashSet<Guid>> BeingReadAsync(Guid tenantId, IReadOnlyList<WorkspaceCandidate> candidates, CancellationToken cancellationToken)
    {
        var interrupted = candidates.Where(candidate => candidate.Invoice is { Status: InvoiceStatus.UnknownResult, LastErrorCode: InvoiceSubmissionOutcomePolicy.OutcomeUnknownCode })
            .Select(candidate => candidate.Invoice!.Id).Distinct().ToArray();
        if (interrupted.Length == 0) return [];
        var attempts = await db.InvoiceSubmissionAttempts.AsNoTracking().Where(attempt => attempt.TenantId == tenantId && interrupted.Contains(attempt.InvoiceId))
            .Select(attempt => new { attempt.InvoiceId, attempt.AttemptNumber, attempt.ExternalReference }).ToListAsync(cancellationToken);
        return attempts.GroupBy(attempt => attempt.InvoiceId)
            .Where(group => InvoiceSubmissionOutcomePolicy.IsBeingRead(InvoiceStatus.UnknownResult, InvoiceSubmissionOutcomePolicy.OutcomeUnknownCode, group.MaxBy(attempt => attempt.AttemptNumber)!.ExternalReference))
            .Select(group => group.Key).ToHashSet();
    }

    // One candidate as its row.
    private static InvoiceWorkspaceItemView Row(WorkspaceCandidate candidate, PageSources sources, RecipientSources recipients)
    {
        var (orderSnapshots, packageDetails, previousPlatformReferencesByPackage, catalog, linesByOrder, invoiceDocumentIds, deliveredLinks, manualInvoiceDocuments,
            manualInvoiceDeliveryStates, deliveryStates, deliveryAttempts, invoiceReadIssues, deliveryRetries, returnDocumentNotes, keptShares, invoicesBeingRead) = sources;
        var invoiceErrorCode = candidate.Invoice is { } shown && invoicesBeingRead.Contains(shown.Id) ? InvoiceSubmissionOutcomePolicy.OutcomeBeingReadCode : candidate.Invoice?.LastErrorCode;
        var orderSnapshotsForItem = orderSnapshots.GetValueOrDefault(candidate.Order.Id);
        var packageDetailsForItem = packageDetails.GetValueOrDefault(candidate.Package.Id);
        var customerName = orderSnapshotsForItem is null
            ? candidate.CustomerName
            : InvoiceWorkspaceLabels.InvoiceWorkspaceCustomerName(orderSnapshotsForItem.CustomerSnapshotJson, orderSnapshotsForItem.InvoiceAddressSnapshotJson, orderSnapshotsForItem.ShipmentAddressSnapshotJson);
        // Without the order's snapshots the buyer is unknown: no tag, no recipient (never "Bireysel" from a missing record).
        var recipient = orderSnapshotsForItem is null ? null : RecipientSummary(candidate, orderSnapshotsForItem, recipients);
        var buyerType = orderSnapshotsForItem is null ? null : OrderBuyerTypes.Label(orderSnapshotsForItem.BuyerType, orderSnapshotsForItem.CustomerSnapshotJson, orderSnapshotsForItem.InvoiceAddressSnapshotJson);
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
            // A line the marketplace named no rate for is stored as 0; it is shown as unknown, never as %0.
            line.VatRate == 0m && InvoiceIssuePolicy.IsLineVatRateUnknown(candidate.Connection.PlatformCode, line.SourceSnapshotJson) ? null : line.VatRate,
            InvoiceWorkspaceLabels.WorkspaceLineImage(catalog, line),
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
            InvoiceWorkspaceLabels.ResolveInvoiceNumber(candidate.Invoice?.InvoiceNumber, packageDetailsForItem?.MarketplaceInvoiceNumber ?? candidate.Package.MarketplaceInvoiceNumber),
            candidate.CanCreateInvoice,
            orderSnapshotsForItem?.ShipmentAddressSnapshotJson ?? candidate.Order.ShipmentAddressSnapshotJson,
            orderSnapshotsForItem?.InvoiceAddressSnapshotJson ?? candidate.Order.InvoiceAddressSnapshotJson,
            workspaceLines,
            invoiceErrorCode,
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
                    && deliveryRetries.GetValueOrDefault(candidate.Invoice.Id)?.View is { State: not "IN_PROGRESS" },
                candidate.ReplacedInvoiceFound, CanUseOldInvoice(candidate), candidate.Invoice is { AttemptMayHaveIssued: true }, candidate.Invoice?.InvoiceType),
            InvoiceNoInvoiceDuePolicy.Wire(candidate.NoInvoiceDue),
            candidate.OrderClass.ReturnChip,
            candidate.OrderClass.MovedToReturns,
            candidate.Invoice is null && !HasMarketplaceInvoiceObservation(candidate) && keptShares.TryGetValue(candidate.Order.Id, out var check)
                && (saleReturnScope == "PARTIAL" ? check.ReturnUnverifiable : check.CancelUnverifiable)
                ? InvoiceSaleReturnPolicy.DiscountNotAllocatableCode : null,
            InvoiceType: candidate.Invoice?.InvoiceType,
            BuyerType: buyerType,
            Recipient: recipient,
            CanUseOldInvoice: CanUseOldInvoice(candidate));
    }

    // "Eski Faturayı Kullan": the new draft waits for the found old invoice and was itself never sent (InvoiceOldInvoiceAdoption.FindPairAsync).
    private static bool CanUseOldInvoice(WorkspaceCandidate candidate) => candidate.ReplacedInvoiceFound && candidate.Invoice is { AttemptMayHaveIssued: false } stopped
        && InvoiceOldInvoiceAdoption.StoppedForOldInvoice(stopped.Status, stopped.LastErrorCode, stopped.ExternalReference);

    // The row's "Fatura Alıcısı" (InvoiceRecipientSummaries): an invoice already issued or past redrafting shows the receiver it
    // froze, with its own type (null when that cannot be read); otherwise the order as it is now, with the recipient decision
    // taken without asking the provider.
    private static InvoiceRecipientSummaryView? RecipientSummary(WorkspaceCandidate candidate, OrderSnapshot order, RecipientSources recipients)
    {
        if (candidate.Invoice is { } invoice && IsIssued(invoice))
            return InvoiceRecipientSummaries.BuildIssued(recipients.FrozenReceivers.GetValueOrDefault(invoice.Id), invoice.InvoiceType, candidate.Connection.PlatformCode,
                order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson);
        var decision = EInvoiceRecipientResolver.ResolveWithoutAsking(candidate.Connection.PlatformCode, order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson,
            taxId => recipients.CachedTaxpayer?.Invoke(taxId, candidate.Connection.Environment));
        return InvoiceRecipientSummaries.Build(order.BuyerType, order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson, candidate.Connection.PlatformCode, decision);
    }

    // The share of the order's amount a row shows (owner, 1 Dec 2026: cancelled units are left out of the total; owner,
    // 6 Nov 2026: so are the returned units of an order not invoiced yet): the total the sale invoice would carry
    // (InvoiceSaleReturns.WithoutCancelled, InvoiceSaleReturnPolicy.KeptTotals) over the order total. A package row shows
    // its amount times this share, so a one-package order shows exactly the invoice total. WithoutCancelled: without the
    // cancelled units; WithReturns: without the returned units too. Only orders with a cancelled unit or a partial return
    // are in the result; a fully cancelled order is not, so it keeps its amount (what was sold).
    private async Task<IReadOnlyDictionary<Guid, (decimal WithoutCancelled, decimal WithReturns, bool CancelUnverifiable, bool ReturnUnverifiable)>> KeptAmountSharesAsync(Guid tenantId,
        IReadOnlyList<WorkspaceCandidate> candidates, IReadOnlyList<OrderLine> lines, CancellationToken cancellationToken)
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
}
