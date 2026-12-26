using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed partial class ReturnIngestionService
{
    // The claim the seller marked received (MarkReturnReceivedAsync: Aksiyon Bekliyor, raw RECEIVED_BY_SELLER) while the
    // marketplace still reports a status from before the receipt.
    internal static bool AwaitsMarketplaceAfterSellerReceipt(string? storedRawStatus, ReturnClaimStatus target) =>
        string.Equals(storedRawStatus, "RECEIVED_BY_SELLER", StringComparison.Ordinal)
        && target is ReturnClaimStatus.Requested or ReturnClaimStatus.AwaitingShipment or ReturnClaimStatus.InTransit;

    // An n11 REQUESTED claim without the buyer's return shipment is a plain request (N11ReturnMapper.ClaimStatus, 18 Dec
    // 2026); until then every REQUESTED claim read as WaitingInAction. A claim stored that way, never shipped, goes back to
    // "Talep Oluşturuldu" on its next read although the state machine has no ActionRequired → Requested step. A seller's
    // receipt (RECEIVED_BY_SELLER) is not touched.
    internal static bool IsN11RequestBeforeShipment(ReturnClaimStatus storedStatus, string? storedRawStatus, string? storedTrackingNumber, ReturnClaimStatus target, string remoteRawStatus) =>
        storedStatus == ReturnClaimStatus.ActionRequired
        && string.Equals(storedRawStatus, "WaitingInAction", StringComparison.Ordinal)
        && string.IsNullOrWhiteSpace(storedTrackingNumber)
        && target == ReturnClaimStatus.Requested
        && string.Equals(remoteRawStatus, "Created", StringComparison.Ordinal);

    private async Task UpsertReturnCore(Guid tenantId, Guid connectionId, RemoteReturnClaim remote, CancellationToken cancellationToken)
    {
        var remoteLines = remote.Lines.Count > 0 ? remote.Lines : TrendyolJsonMapper.ReturnLines(remote.RawJson);
        var claimLevelTarget = MarketplaceReturnStatus.Canonicalize(remote.RawStatus, remote.CargoTrackingLink);
        var remoteLineStatuses = remoteLines.Select(x => x.RawStatus).ToList();
        // A claim that mixes accepted lines with lines still waiting for the seller stays actionable; one whose lines
        // were decided both ways (accepted and rejected) is approved in part (ReturnClaimPartialApprovalPolicy).
        var target = ReturnLineStatusPolicy.Resolve(claimLevelTarget, remoteLineStatuses);
        var lineStatusOverrides = target != claimLevelTarget;
        var allLinesKnown = remoteLineStatuses.Count > 0 && remoteLineStatuses.All(x => !string.IsNullOrWhiteSpace(x));
        if (lineStatusOverrides && target == ReturnClaimStatus.ActionRequired) remote = remote with { RawStatus = "WaitingInAction" };
        if (lineStatusOverrides && target == ReturnClaimStatus.Suspended) remote = remote with { RawStatus = remoteLineStatuses.First(ReturnLineStatusPolicy.IsUnderMarketplaceReview)! };
        if (!ReturnClaimStoragePolicy.ShouldPersist(target))
        {
            if (!await RemoveCancelledReturnClaim(tenantId, connectionId, remote, cancellationToken)) run.SkippedCount++;
            run.ReadReturnSkipReason = "Pazaryerinde kapanmış veya iptal edilmiş talep; panelde tutulmaz.";
            return;
        }

        var order = await ClaimOrderAsync(tenantId, connectionId, remote, cancellationToken);
        if (order is null)
        {
            await RecordIssue(tenantId, $"return-order:{connectionId}:{remote.ExternalOrderId}", "RETURN_ORDER_NOT_FOUND", "İade talebinin siparişi panelde bulunamadı; iade talebi kaydedilmedi.", cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            run.ReadReturnFailReason = "Bağlı sipariş panelde bulunamadı; talep kaydedilmedi.";
            return;
        }
        // A previous scan may have reconstructed the order after recording the
        // diagnostic. Resolve that stale diagnostic on the next successful read.
        await ResolveIssue(tenantId, $"return-order:{connectionId}:{remote.ExternalOrderId}", cancellationToken);
        var now = timeProvider.GetUtcNow(); var claim = await db.ReturnClaims.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ExternalClaimId == remote.ExternalClaimId, cancellationToken);
        var storedStatusUnknown = claim is not null && (claim.Status == ReturnClaimStatus.Unknown || MarketplaceReturnStatus.Canonicalize(claim.RawStatus) == ReturnClaimStatus.Unknown);
        // Freshness is decided once for the whole read: an older snapshot than the one stored changes neither the
        // claim's status, its lines, its open decisions nor a pending "Stoğa Ekle"; only non-empty cargo facts merge.
        LogExchangeReplacementInfo(remote);
        var previousStatus = claim?.Status;
        var remoteIsFresh = claim is null || !IsStaleReturnObservation(claim.LastRemoteModifiedAt, remote.LastModifiedAt);
        if (claim is null)
        {
            claim = NewReturnClaim(tenantId, connectionId, order.Id, remote, target, now); db.ReturnClaims.Add(claim);
            run.InsertedCount++;
            run.NoteReconciliationCatch(db, ReconciliationCatchKinds.Return, tenantId, connectionId, remote.ExternalClaimId, claim.Id,
                remote.RequestedAt, now);
        }
        else
        {
            await ApplyReadToStoredClaimAsync(tenantId, connectionId, claim, remote, target, lineStatusOverrides, allLinesKnown, remoteIsFresh, now, cancellationToken);
        }
        if (!remoteIsFresh)
        {
            // An older snapshot: its lines, its status word and its outcome are history the stored read already
            // replaced, so they neither rewrite a line nor settle a decision or a pending stock choice.
            await db.SaveChangesAsync(cancellationToken);
            return;
        }
        await NoteUnknownReturnStatusAsync(tenantId, connectionId, remote, target, storedStatusUnknown, cancellationToken);
        var lineStatuses = await UpsertReturnLinesAsync(tenantId, connectionId, claim, previousStatus, order, remoteLines, cancellationToken);
        await SettleClaimReadAsync(tenantId, claim, target, remote.RawStatus, lineStatuses, now, cancellationToken);
    }

    // The claim's order in the panel; when the panel lacks it, the order a Trendyol or Hepsiburada claim carries is stored first.
    private async Task<Order?> ClaimOrderAsync(Guid tenantId, Guid connectionId, RemoteReturnClaim remote, CancellationToken cancellationToken)
    {
        var order = await db.Orders.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && (x.ExternalOrderId == remote.ExternalOrderId || x.OrderNumber == remote.ExternalOrderId), cancellationToken);
        if (order is null)
        {
            // Claims carry order-line identity even when the order falls
            // outside the order API history window. Reconstruct a minimal
            // local read model from the platform's own claim contract rather
            // than issuing a doomed remote lookup per claim.
            var platformCode = await ConnectionPlatformCode(tenantId, connectionId, cancellationToken);
            // Only Trendyol and Hepsiburada claims carry the order lines; an
            // n11/Pazarama claim would build a Trendyol-shaped empty order that
            // is never filled, so those are reported below and skipped.
            var claimOrder = platformCode switch
            {
                PlatformCodes.Hepsiburada => HepsiburadaJsonMapper.OrderFromReturnClaim(remote.RawJson),
                PlatformCodes.Trendyol => TrendyolJsonMapper.OrderFromReturnClaim(remote.RawJson),
                _ => null
            };
            if (claimOrder is not null)
            {
                // The claim already contains the product snapshot. Avoid
                // remote product lookups during a historical return scan.
                await UpsertOrder(tenantId, connectionId, claimOrder, cancellationToken);
                await ResolveIssue(tenantId, $"return-order:{connectionId}:{remote.ExternalOrderId}", cancellationToken);
                order = await db.Orders.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && (x.ExternalOrderId == remote.ExternalOrderId || x.OrderNumber == remote.ExternalOrderId), cancellationToken);
            }
        }
        return order;
    }

    // Review, 18 Nov 2026: whether a Trendyol exchange claim carries the exchange package block at all (no content, no
    // customer data), so its live shape can be checked in the worker's log.
    private void LogExchangeReplacementInfo(RemoteReturnClaim remote)
    {
        if (remote.ReplacementInfoPresent is { } replacementPresent && remote.CustomerRequest == ReturnCustomerRequestPolicy.Change)
            (db.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance).CreateLogger<ReturnIngestionService>()
                .LogInformation("Exchange claim {ExternalClaimId} read: replacementOutboundpackageinfo present={Present}, package id={HasPackageId}", remote.ExternalClaimId, replacementPresent, remote.ReplacementPackage is not null);
    }

    // A read of a claim already stored: its status, the facts a fresh read brings, the facts any read merges, and a lapsed
    // manual exchange mark; the claim's version moves once when anything changed.
    private async Task ApplyReadToStoredClaimAsync(Guid tenantId, Guid connectionId, ReturnClaim claim, RemoteReturnClaim remote, ReturnClaimStatus target,
        bool lineStatusOverrides, bool allLinesKnown, bool remoteIsFresh, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var previousRawStatus = claim.RawStatus;
        var previousClaimStatus = claim.Status;
        var approvedOnReadDay = target == ReturnClaimStatus.Completed ? await ApprovedOnReadDayAsync(tenantId, connectionId, claim, now, cancellationToken) : null;
        var claimChanged = await ApplyStatusReadAsync(tenantId, connectionId, claim, remote, target, lineStatusOverrides, allLinesKnown, remoteIsFresh, cancellationToken);
        if (remoteIsFresh) claimChanged |= ApplyFreshClaimFacts(claim, remote, previousRawStatus);
        claimChanged |= ApplyMergedClaimFacts(claim, remote, remoteIsFresh, previousClaimStatus, approvedOnReadDay);
        // The owner's "Değişim Onaylandı" mark stands only on a rejected claim: one the marketplace reopened or accepted
        // loses it, and the owner is told (review, 18 Nov 2026).
        if (ReturnCustomerRequestPolicy.ManualMarkLapses(claim.ResolvedWithSource, claim.Status))
        {
            var shipMarkRemoved = ExchangeResendRules.ClearManualExchangeMark(claim); claimChanged = true;
            await RecordIssue(tenantId, $"return-exchange-mark-lapsed:{claim.Id:N}", "RETURN_EXCHANGE_MARK_LAPSED",
                $"{claim.ExternalClaimId} numaralı iade elle Değişim Onaylandı olarak işaretlenmişti; pazaryeri iadeyi artık reddedilmiş göstermiyor ({remote.RawStatus}). İşaret kaldırıldı."
                    + (shipMarkRemoved ? ExchangeResendRules.ShipMarkAlsoRemovedText : ""), cancellationToken);
        }
        if (claimChanged) { claim.UpdatedAt = now; claim.BumpVersion(); run.UpdatedCount++; }
    }

    // The claim's status, raw status and marketplace change time after a read; true when one of them changed.
    private async Task<bool> ApplyStatusReadAsync(Guid tenantId, Guid connectionId, ReturnClaim claim, RemoteReturnClaim remote, ReturnClaimStatus target,
        bool lineStatusOverrides, bool allLinesKnown, bool remoteIsFresh, CancellationToken cancellationToken)
    {
        var claimChanged = false;
        // A partial line decision waits for the lines' own statuses, except on a marketplace that decides the whole
        // claim (Shopify, Hepsiburada; ReturnDecisionScope): it never reports a line apart, so the claim follows what
        // the marketplace says on the next read instead of waiting forever (report item 8).
        var partialLineDecisionPending = string.Equals(claim.RawStatus, "PARTIAL_LINE_DECISION_PENDING", StringComparison.Ordinal) && !allLinesKnown
            && !ReturnDecisionScope.IsWholeClaim(await ConnectionPlatformCode(tenantId, connectionId, cancellationToken));
        var n11RequestBeforeShipment = remoteIsFresh && IsN11RequestBeforeShipment(claim.Status, claim.RawStatus, claim.CargoTrackingNumber, target, remote.RawStatus)
            && await ConnectionPlatformCode(tenantId, connectionId, cancellationToken) == PlatformCodes.N11;
        if (remoteIsFresh && !partialLineDecisionPending && (lineStatusOverrides || n11RequestBeforeShipment || ReturnClaimStateMachine.CanTransition(claim.Status, target)))
        {
            // CanTransition allows staying in the same status; a read that brings the same status, raw status and
            // change time is not an update (no Version or UpdatedAt bump).
            claimChanged = ReturnStatusObservationChanges(claim, target, remote.RawStatus, remote.LastModifiedAt);
            claim.Status = target;
            claim.RawStatus = remote.RawStatus;
            claim.LastRemoteModifiedAt = remote.LastModifiedAt ?? claim.LastRemoteModifiedAt;
        }
        else if (remoteIsFresh && !partialLineDecisionPending && AwaitsMarketplaceAfterSellerReceipt(claim.RawStatus, target))
        {
            // SIPARIS-STOK-1: the seller marked the return received (Teslim Aldım, a whole-claim marketplace) and the
            // marketplace still reports it as requested or on its way. That is not a refused transition: the claim
            // stays Aksiyon Bekliyor with its RECEIVED_BY_SELLER mark (so the next read does not raise it either),
            // and only the marketplace's change time is kept.
            if (remote.LastModifiedAt is not null && claim.LastRemoteModifiedAt != remote.LastModifiedAt)
            {
                claim.LastRemoteModifiedAt = remote.LastModifiedAt;
                claimChanged = true;
            }
        }
        else if (remoteIsFresh && !partialLineDecisionPending
            && (claim.Status != target || !string.Equals(claim.RawStatus, remote.RawStatus, StringComparison.Ordinal) || (remote.LastModifiedAt is not null && claim.LastRemoteModifiedAt != remote.LastModifiedAt)))
        {
            // A refused transition still records what the marketplace
            // reports, so the claim is not re-read as unchanged forever;
            // the marketplace's own outcome (approved, rejected, completed)
            // is authoritative even where the local workflow would refuse it.
            var authoritative = ReturnClaimStateMachine.IsAuthoritativeRemoteOutcome(claim.Status, target);
            var previousStatus = claim.Status;
            if (authoritative) claim.Status = target;
            claim.RawStatus = remote.RawStatus;
            claim.LastRemoteModifiedAt = remote.LastModifiedAt ?? claim.LastRemoteModifiedAt;
            claimChanged = true;
            if (previousStatus != target)
                await RecordIssue(tenantId, $"return-transition:{claim.Id:N}:{Wire(target)}", "RETURN_STATUS_TRANSITION_REFUSED",
                    authoritative
                        ? $"{claim.ExternalClaimId} numaralı iade pazaryerinde {remote.RawStatus} olarak sonuçlandı; paneldeki {Wire(previousStatus)} durumu pazaryerine göre güncellendi."
                        : $"{claim.ExternalClaimId} numaralı iade için pazaryeri {remote.RawStatus} bildirdi ancak paneldeki {Wire(previousStatus)} durumundan bu geçiş yapılamıyor; ham durum güncellendi.",
                    cancellationToken);
        }
        return claimChanged;
    }

    // What only a fresh read changes: the reason and the action deadline; true when one of them changed.
    private static bool ApplyFreshClaimFacts(ReturnClaim claim, RemoteReturnClaim remote, string previousRawStatus)
    {
        var claimChanged = false;
        if (!string.Equals(claim.ReasonCode, remote.ReasonCode, StringComparison.Ordinal)) { claim.ReasonCode = remote.ReasonCode; claimChanged = true; }
        if (!string.Equals(claim.ReasonText, remote.ReasonText, StringComparison.Ordinal)) { claim.ReasonText = remote.ReasonText; claimChanged = true; }
        var (dueAt, dueEstimated) = ReturnActionDuePolicy.Next(claim.ActionDueAt, claim.ActionDueAtEstimated, previousRawStatus, remote.ActionDueAt, remote.ActionDueAtEstimated, remote.RawStatus);
        if (claim.ActionDueAt != dueAt || claim.ActionDueAtEstimated != dueEstimated) { claim.ActionDueAt = dueAt; claim.ActionDueAtEstimated = dueEstimated; claimChanged = true; }
        return claimChanged;
    }

    // What any read merges, an older snapshot too, each by its own rule: cargo, outcome, request date, refunded amount,
    // the customer's request, the exchange package and how the claim was closed; true when one of them changed.
    private static bool ApplyMergedClaimFacts(ReturnClaim claim, RemoteReturnClaim remote, bool remoteIsFresh, ReturnClaimStatus previousClaimStatus, DateTimeOffset? approvedOnReadDay)
    {
        var claimChanged = false;
        var remoteCargoProvider = string.IsNullOrWhiteSpace(remote.CargoProviderName) ? null : remote.CargoProviderName.Trim();
        var remoteCargoTracking = string.IsNullOrWhiteSpace(remote.CargoTrackingNumber) ? null : remote.CargoTrackingNumber.Trim();
        // Cargo may be returned by a historical/status replay with an old
        // or missing lastModifiedDate. Merge non-empty cargo independently
        // of the claim timestamp, but never replace known values with null.
        if (remoteCargoProvider is not null && !string.Equals(claim.CargoProviderName, remoteCargoProvider, StringComparison.Ordinal)) { claim.CargoProviderName = remoteCargoProvider; claimChanged = true; }
        if (remoteCargoTracking is not null && !string.Equals(claim.CargoTrackingNumber, remoteCargoTracking, StringComparison.Ordinal)) { claim.CargoTrackingNumber = remoteCargoTracking; claimChanged = true; }
        var remoteCargoTrackingLink = SafeReturnTrackingLink(remote.CargoTrackingLink);
        if (remoteCargoTrackingLink is not null && !string.Equals(claim.CargoTrackingLink, remoteCargoTrackingLink, StringComparison.Ordinal)) { claim.CargoTrackingLink = remoteCargoTrackingLink; claimChanged = true; }
        var (packageState, decidedAt) = NextReturnOutcomeFacts(claim.RejectedPackageState, claim.DecidedAt, previousClaimStatus, claim.Status, remote.RejectedPackageState, remote.DecidedAt, approvedOnReadDay);
        if (!string.Equals(claim.RejectedPackageState, packageState, StringComparison.Ordinal)) { claim.RejectedPackageState = packageState; claimChanged = true; }
        if (claim.DecidedAt != decidedAt) { claim.DecidedAt = decidedAt; claimChanged = true; }
        // The request date does not change with the claim's state, so any read that brings it fills or corrects it
        // (also an older snapshot); a read without it leaves the stored date.
        if (remote.RequestedAt?.ToUniversalTime() is { } requestedAt && claim.RequestedAt != requestedAt) { claim.RequestedAt = requestedAt; claimChanged = true; }
        // The refunded amount the marketplace reports (Hepsiburada refundAmount, read only on a Refunded claim): a read
        // that brings it sets it; a refunded read without it leaves the stored amount (unknown is never "nothing
        // refunded"). A fresh read of a claim no longer refunded (rejected, reversed) drops it, so an old refund is never
        // shown; an older snapshot changes nothing (it neither drops nor brings back an amount).
        var nextRefundAmount = !remoteIsFresh ? claim.RefundAmount
            : remote.RefundAmount is { } refundAmount ? refundAmount
            : string.Equals(remote.RawStatus.Trim(), HepsiburadaJsonMapper.RefundedClaimStatus, StringComparison.OrdinalIgnoreCase) ? claim.RefundAmount
            : null;
        if (claim.RefundAmount != nextRefundAmount) { claim.RefundAmount = nextRefundAmount; claimChanged = true; }
        // What the customer asked for is kept once known; a read that does not say it leaves it as it is.
        if (remote.CustomerRequest is { } customerRequest && !string.Equals(claim.CustomerRequest, customerRequest, StringComparison.Ordinal)) { claim.CustomerRequest = customerRequest; claimChanged = true; }
        // The exchange package Trendyol names (getClaims replacementOutboundpackageinfo) is kept once read; a read without
        // it leaves what is known (unknown is never "no package").
        if (remote.ReplacementPackage is { } replacement && ApplyReplacementPackage(claim, replacement)) claimChanged = true;
        // How the claim was closed, as the marketplace says it (Hepsiburada's finalizedWith); a read that says nothing keeps it.
        if (remote.ResolvedWith is { } resolvedWith && (!string.Equals(claim.ResolvedWith, resolvedWith, StringComparison.Ordinal) || claim.ResolvedWithSource is not null))
        { claim.ResolvedWith = resolvedWith; claim.ResolvedWithSource = null; claimChanged = true; }
        return claimChanged;
    }

    // A status word the panel does not know leaves the claim Unknown, without Onayla/Reddet (report item 9); the
    // issue tells the owner which word came, and the next read with a known word closes it.
    private async Task NoteUnknownReturnStatusAsync(Guid tenantId, Guid connectionId, RemoteReturnClaim remote, ReturnClaimStatus target, bool storedStatusUnknown, CancellationToken cancellationToken)
    {
        var unknownStatusIssueKey = $"return-status-unknown:{connectionId:N}:{remote.ExternalClaimId}";
        if (target == ReturnClaimStatus.Unknown)
            await RecordIssue(tenantId, unknownStatusIssueKey, "RETURN_STATUS_UNKNOWN",
                $"{remote.ExternalClaimId} numaralı iade için pazaryeri tanınmayan bir durum bildirdi ({(string.IsNullOrWhiteSpace(remote.RawStatus) ? "boş" : remote.RawStatus)}); iade \"Bilinmiyor\" olarak bırakıldı ve panelden işlem açılmadı. Kararı pazaryeri panelinden kontrol edin.", cancellationToken);
        else if (storedStatusUnknown)
            await ResolveIssue(tenantId, unknownStatusIssueKey, cancellationToken);
    }

    // The claim's lines as the read brings them, each matched to its order line; the stored raw status of every line the
    // read names, for the open decisions.
    private async Task<Dictionary<Guid, string?>> UpsertReturnLinesAsync(Guid tenantId, Guid connectionId, ReturnClaim claim, ReturnClaimStatus? previousStatus, Order order,
        IReadOnlyList<RemoteReturnLine> remoteLines, CancellationToken cancellationToken)
    {
        // Hepsiburada and Shopify give no line a status: the claim's own then speaks for its lines. In a read that names the
        // status of some lines only, a line without one is unknown, never the claim's.
        (ReturnClaimStatus Before, ReturnClaimStatus After)? claimStatuses = previousStatus is { } before && remoteLines.All(line => string.IsNullOrWhiteSpace(line.RawStatus))
            ? (before, claim.Status)
            : null;
        var lineStatuses = new Dictionary<Guid, string?>();
        // The claim's open "line not linked" notices, read once per claim.
        var unlinkedPrefix = ReturnLineUnlinkedIssueKey(connectionId, claim.ExternalClaimId, "");
        var openUnlinkedIssues = (await db.OperationalIssues.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.Status != IssueStatus.Resolved && x.DedupeKey.StartsWith(unlinkedPrefix))
                .Select(x => x.DedupeKey).ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var remoteLine in remoteLines)
            await UpsertReturnLineAsync(tenantId, connectionId, claim, order, remoteLine, claimStatuses, openUnlinkedIssues, lineStatuses, cancellationToken);
        return lineStatuses;
    }

    private async Task UpsertReturnLineAsync(Guid tenantId, Guid connectionId, ReturnClaim claim, Order order, RemoteReturnLine remoteLine,
        (ReturnClaimStatus Before, ReturnClaimStatus After)? claimStatuses, HashSet<string> openUnlinkedIssues, Dictionary<Guid, string?> lineStatuses, CancellationToken cancellationToken)
    {
        var candidateIds = new[] { remoteLine.ExternalOrderLineId }
            .Concat(remoteLine.AlternateExternalOrderLineIds ?? [])
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        OrderLine? orderLine = null;
        foreach (var candidateId in candidateIds)
        {
            orderLine = await db.OrderLines.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.OrderId == order.Id && x.ExternalLineId == candidateId, cancellationToken);
            if (orderLine is not null) break;
        }
        // A claimed line the order does not have is reported instead of dropped without a trace.
        var unlinkedIssueKey = ReturnLineUnlinkedIssueKey(connectionId, claim.ExternalClaimId, remoteLine.ExternalLineId);
        if (orderLine is null)
        {
            await RecordIssue(tenantId, unlinkedIssueKey, ReturnLineUnlinkedCode,
                candidateIds.Length == 0
                    ? $"{claim.ExternalClaimId} numaralı iadenin bir kaleminin siparişteki hangi kaleme ait olduğu bildirilmedi (doğrulanmamış iade kalemi); iade bu kalem olmadan kaydedildi."
                    : $"{claim.ExternalClaimId} numaralı iadenin bir kalemi siparişteki kalemlerle eşleşmedi; iade bu kalem olmadan kaydedildi.", cancellationToken);
            return;
        }
        // The line now matches an order line (the order was read after the claim): the earlier "not linked" notice
        // no longer holds (audit 14 Nov 2026: five stayed open after their lines were linked).
        if (openUnlinkedIssues.Contains(unlinkedIssueKey)) await ResolveIssue(tenantId, unlinkedIssueKey, cancellationToken);
        var line = await db.ReturnLines.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ClaimId == claim.Id && x.ExternalLineId == remoteLine.ExternalLineId, cancellationToken);
        // A line whose returned quantity the marketplace did not say is not stored with a guessed quantity: an issue
        // is recorded, and a quantity read earlier is kept (report item 10).
        var quantityIssueKey = ReturnLineQuantityIssueKey(connectionId, claim.ExternalClaimId, remoteLine.ExternalLineId);
        if (remoteLine.Quantity <= 0)
        {
            await RecordIssue(tenantId, quantityIssueKey, ReturnLineQuantityCode,
                $"{claim.ExternalClaimId} numaralı iadenin bir kaleminde adet bilinmiyor; pazaryeri iade adedini göndermedi. Kalem adetsiz kaydedilmedi, iade kararını pazaryeri panelinden kontrol edin.", cancellationToken);
            if (line is not null) lineStatuses[line.Id] = line.RawStatus;
            return;
        }
        // The issue only stands for a line that was never stored; resolving it on the line's first store keeps the
        // lookup off every later read.
        if (line is null) await ResolveIssue(tenantId, quantityIssueKey, cancellationToken);
        if (line is null) db.ReturnLines.Add(line = new ReturnLine
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ClaimId = claim.Id,
            OrderLineId = orderLine.Id,
            ExternalLineId = remoteLine.ExternalLineId,
            Quantity = remoteLine.Quantity,
            RawStatus = remoteLine.RawStatus,
            AcceptDetail = remoteLine.AcceptDetail,
            MarketplaceNote = remoteLine.Note,
            Resolved = remoteLine.Resolved,
            AcceptedBySeller = remoteLine.AcceptedBySeller
        });
        else
        {
            line.Quantity = remoteLine.Quantity;
            var wasTurnedDown = IsTurnedDown(claimStatuses?.Before ?? MarketplaceReturnStatus.Canonicalize(line.RawStatus));
            if (!string.IsNullOrWhiteSpace(remoteLine.RawStatus)) line.RawStatus = remoteLine.RawStatus;
            var turnedDown = IsTurnedDown(claimStatuses?.After ?? MarketplaceReturnStatus.Canonicalize(line.RawStatus));
            if (turnedDown != wasTurnedDown) await NoteRestockOfTurnedDownLineAsync(claim, line, orderLine, turnedDown, cancellationToken);
            line.AcceptDetail = remoteLine.AcceptDetail ?? line.AcceptDetail; line.MarketplaceNote = remoteLine.Note ?? line.MarketplaceNote;
            line.Resolved = remoteLine.Resolved ?? line.Resolved; line.AcceptedBySeller = remoteLine.AcceptedBySeller
            ?? line.AcceptedBySeller;
        }
        lineStatuses[line.Id] = line.RawStatus;
    }

    private static bool IsTurnedDown(ReturnClaimStatus status) => status is ReturnClaimStatus.Rejected or ReturnClaimStatus.Cancelled;

    // Scan row U-2: a line whose units went back to stock with its approval, which the marketplace then rejected or cancelled
    // (Trendyol may check an approved return and reject it). The stock is not taken down on its own: the owner is told to check it. Raised when the
    // line is turned down, not on every read after it (an issue the owner closed stays closed), and closed when it turns back.
    private async Task NoteRestockOfTurnedDownLineAsync(ReturnClaim claim, ReturnLine line, OrderLine orderLine, bool turnedDown, CancellationToken cancellationToken)
    {
        var key = $"return-restock-rejected:{line.Id:N}";
        if (!turnedDown) { await ResolveIssue(line.TenantId, key, cancellationToken); return; }
        var restocked = await db.ReturnStockDispositions.AsNoTracking()
            .Where(x => x.TenantId == line.TenantId && x.ReturnLineId == line.Id && x.Disposition == ReturnStockDispositionKind.Pass)
            .SumAsync(x => x.Quantity, cancellationToken);
        if (restocked <= 0) return;
        await RecordIssue(line.TenantId, key, "RETURN_RESTOCKED_LINE_REJECTED",
            $"{claim.ExternalClaimId} numaralı iadede {orderLine.Sku} stok kodlu ürünün {StockMovementWriter.Units(restocked)} adedi stoğa eklenmişti; pazaryeri bu ürünün iadesini sonradan reddetti ya da iptal etti. "
                + "Stok kendiliğinden düşürülmedi; stoğu kontrol edip gerekirse elle düzeltin.", cancellationToken);
    }

    // What a fresh read settles: the open decisions, a pending "Stoğa Ekle" and a Hepsiburada exchange's invoice resend.
    private async Task SettleClaimReadAsync(Guid tenantId, ReturnClaim claim, ReturnClaimStatus target, string remoteRawStatus, Dictionary<Guid, string?> lineStatuses, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await ReconcileReturnDecisionAsync(tenantId, claim.Id, target, remoteRawStatus, lineStatuses, now, cancellationToken);
        // A "Stoğa Ekle" kept while the approval was unclear is applied once this read shows the lines approved, or
        // dropped when it shows them rejected; committed with the read, under the lines' locks.
        var claimId = claim.Id;
        await ReturnPendingStock.SettleAndSaveAsync(db, () => ReturnPendingStock.SettleClaimAsync(db, tenantId, claimId, $"return-stock:{claimId:N}", now, cancellationToken), cancellationToken);
        // Owner decision (6 Nov 2026): a Hepsiburada claim closed as an exchange sends the order's delivered invoice link again.
        if (await HepsiburadaExchangeInvoiceResend.QueueAsync(db, tenantId, claim,
                configuration.GetValue<bool>("FeatureFlags:ExternalWrites"),
                configuration.GetValue<bool>("FeatureFlags:InvoiceMarketplaceDeliveryWrites"),
                now, cancellationToken))
            await ExchangeInvoiceResendNotices.SaveAsync(db, claim, cancellationToken);
    }

    // The notices of a return line the panel does not hold: not matched to an order line, or its quantity not read.
    internal const string ReturnLineUnlinkedCode = "RETURN_LINE_ORDER_LINE_NOT_FOUND";
    internal const string ReturnLineQuantityCode = "RETURN_LINE_QUANTITY_UNKNOWN";
    internal static readonly string[] UnreadReturnLineCodes = [ReturnLineUnlinkedCode, ReturnLineQuantityCode];

    internal static string ReturnLineQuantityIssueKey(Guid connectionId, string externalClaimId, string externalLineId) =>
        $"return-line-quantity:{connectionId:N}:{externalClaimId}:{externalLineId}";

    internal static string ReturnLineUnlinkedIssueKey(Guid connectionId, string externalClaimId, string externalLineId) =>
        $"return-line-unlinked:{connectionId}:{externalClaimId}:{externalLineId}";

    // A read whose marketplace change time is older than the one stored is stale. A read without a change time (or a
    // claim stored without one) cannot be called stale: unknown stays unknown, so it is taken as fresh.
    internal static bool IsStaleReturnObservation(DateTimeOffset? storedModifiedAt, DateTimeOffset? remoteModifiedAt) =>
        remoteModifiedAt is { } remoteAt && storedModifiedAt is { } storedAt && remoteAt < storedAt;

    // A decision whose outcome is still open: sent (PENDING/SUBMITTED),
    // waiting on an unclear marketplace answer (MANUAL_REVIEW with an
    // EXTERNAL_EFFECT_* code), closed as unresolved or taken for not applied
    // (unless the owner decided its lines again), is settled by what the
    // marketplace reports. A decision that names its lines is settled by those
    // lines (the claim's other lines may still wait for their own decision);
    // one recorded before its lines were kept is settled by the claim status,
    // and only when it is the latest, as before.
    private async Task ReconcileReturnDecisionAsync(Guid tenantId, Guid claimId, ReturnClaimStatus target, string remoteRawStatus, IReadOnlyDictionary<Guid, string?> lineStatuses, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var decisions = await db.ReturnDecisions
            .Where(x => x.TenantId == tenantId && x.ClaimId == claimId
                && (x.Status == "PENDING" || x.Status == "SUBMITTED"
                    || x.Status == "MANUAL_REVIEW" && x.ErrorCode != null && x.ErrorCode.StartsWith("EXTERNAL_EFFECT_")
                    || x.Status == "FAILED" && (x.ErrorCode == ReturnPendingStockPolicy.UnresolvedCode || x.ErrorCode == ReturnPendingStockPolicy.NotAppliedCode)))
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(cancellationToken);
        for (var index = 0; index < decisions.Count; index++)
        {
            var decision = decisions[index];
            if (decision.ReturnLineIds is not { Length: > 0 } && index > 0) continue;
            if (await ReturnNotAppliedDecisions.SupersededAsync(db, decision, cancellationToken)) continue;
            var decisionTarget = decision.ReturnLineIds is { Length: > 0 } decisionLineIds
                ? ReturnDecisionLinePolicy.Outcome(target, decisionLineIds.Select(lineId => lineStatuses.GetValueOrDefault(lineId)).ToList())
                : target;
            if (ReconciledReturnDecision(decision.Action, decision.Status, decisionTarget, remoteRawStatus) is not { } outcome) continue;
            decision.Status = outcome.Status;
            decision.ErrorCode = outcome.ErrorCode;
            if (outcome.Status != "SUBMITTED") decision.CompletedAt = now;
        }
    }

    internal static (string Status, string? ErrorCode)? ReconciledReturnDecision(string action, string currentStatus, ReturnClaimStatus target, string remoteRawStatus)
    {
        var confirmed = action == "APPROVE" && target is ReturnClaimStatus.Approved or ReturnClaimStatus.Completed
            || action == "REJECT" && target is ReturnClaimStatus.Rejected or ReturnClaimStatus.Disputed
            || action == "PREAPPROVAL_CONFIRM" && (target is ReturnClaimStatus.AwaitingShipment or ReturnClaimStatus.InTransit
                || target == ReturnClaimStatus.ActionRequired && !HepsiburadaReturnActionPolicy.IsAwaitingPreApproval(remoteRawStatus));
        var conflictingTerminal = action == "APPROVE" && target is ReturnClaimStatus.Rejected or ReturnClaimStatus.Cancelled
            || action == "REJECT" && target is ReturnClaimStatus.Approved or ReturnClaimStatus.Completed
            || action == "PREAPPROVAL_CONFIRM" && target is ReturnClaimStatus.Approved or ReturnClaimStatus.Rejected or ReturnClaimStatus.Cancelled;
        if (confirmed) return ("SUCCEEDED", null);
        // An unresolved or not applied decision only ever moves on to a confirmed outcome.
        if (currentStatus == "FAILED") return null;
        if (conflictingTerminal) return ("MANUAL_REVIEW", "RETURN_ACTION_READBACK_CONFLICT");
        return currentStatus is "PENDING" or "SUBMITTED" ? ("SUBMITTED", null) : null;
    }

    // Returns true when the claim was kept as Cancelled because it has history.
    private async Task<bool> RemoveCancelledReturnClaim(Guid tenantId, Guid connectionId, RemoteReturnClaim remote, CancellationToken cancellationToken)
    {
        var stored = await db.ReturnClaims.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ExternalClaimId == remote.ExternalClaimId)
            .Select(x => new { x.Id, x.LastRemoteModifiedAt })
            .SingleOrDefaultAsync(cancellationToken);
        if (stored is null) return false;
        // An older "cancelled" read than the stored one neither deletes the claim nor cancels it (RET-01).
        if (IsStaleReturnObservation(stored.LastRemoteModifiedAt, remote.LastModifiedAt)) return false;
        var claimId = stored.Id;
        var now = timeProvider.GetUtcNow();
        if (!await CancelledReturnClaimCleanup.RemoveOrRetainAsync(db, tenantId, claimId, remote.RawStatus, remote.LastModifiedAt, now, cancellationToken)) return false;
        await ReconcileReturnDecisionAsync(tenantId, claimId, ReturnClaimStatus.Cancelled, remote.RawStatus, new Dictionary<Guid, string?>(), now, cancellationToken);
        await ReturnPendingStock.SettleAndSaveAsync(db, () => ReturnPendingStock.SettleClaimAsync(db, tenantId, claimId, $"return-stock:{claimId:N}", now, cancellationToken), cancellationToken);
        return true;
    }

    // Whether a read of a claim says anything new about its status: another status, raw status or marketplace change time.
    internal static bool ReturnStatusObservationChanges(ReturnClaim claim, ReturnClaimStatus target, string remoteRawStatus, DateTimeOffset? remoteLastModifiedAt) =>
        claim.Status != target
        || !string.Equals(claim.RawStatus, remoteRawStatus, StringComparison.Ordinal)
        || (remoteLastModifiedAt is not null && claim.LastRemoteModifiedAt != remoteLastModifiedAt);

    internal static ReturnClaim NewReturnClaim(Guid tenantId, Guid connectionId, Guid orderId, RemoteReturnClaim remote, ReturnClaimStatus status, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        OrderId = orderId,
        ExternalClaimId = remote.ExternalClaimId,
        Status = status,
        RawStatus = remote.RawStatus,
        CargoProviderName = string.IsNullOrWhiteSpace(remote.CargoProviderName) ? null : remote.CargoProviderName.Trim(),
        CargoTrackingNumber = string.IsNullOrWhiteSpace(remote.CargoTrackingNumber) ? null : remote.CargoTrackingNumber.Trim(),
        CargoTrackingLink = SafeReturnTrackingLink(remote.CargoTrackingLink),
        ReasonCode = remote.ReasonCode,
        ReasonText = remote.ReasonText,
        ActionDueAt = remote.ActionDueAt,
        ActionDueAtEstimated = remote.ActionDueAtEstimated,
        LastRemoteModifiedAt = remote.LastModifiedAt,
        RejectedPackageState = status == ReturnClaimStatus.Rejected ? remote.RejectedPackageState : null,
        DecidedAt = status is ReturnClaimStatus.Approved or ReturnClaimStatus.Rejected ? remote.DecidedAt?.ToUniversalTime() : null,
        CustomerRequest = remote.CustomerRequest,
        ReplacementPackageId = remote.ReplacementPackage?.PackageId,
        ReplacementCargoProviderName = remote.ReplacementPackage?.CargoProviderName,
        ReplacementCargoTrackingNumber = remote.ReplacementPackage?.CargoTrackingNumber,
        ReplacementCargoTrackingLink = SafeReturnTrackingLink(remote.ReplacementPackage?.CargoTrackingLink),
        ResolvedWith = remote.ResolvedWith,
        RequestedAt = remote.RequestedAt?.ToUniversalTime(),
        RefundAmount = remote.RefundAmount,
        CreatedAt = now,
        UpdatedAt = now,
        Version = 1
    };

    // The rejected package state and the decision date after a read. A new outcome drops the old outcome's date (a
    // Trendyol claim is dated again from its audits); a date the read brings is kept only for an approved or rejected
    // claim. A refund completes an approval and is no new decision: an approved claim that completes keeps its approval
    // date, and one never read as approved has none (the refund's own date is not the approval's) unless the approval's day is
    // proven (ApprovedOnReadDay). A package that left (or is never sent back) does not go back to waiting on an older read.
    internal static (string? RejectedPackageState, DateTimeOffset? DecidedAt) NextReturnOutcomeFacts(
        string? currentPackageState, DateTimeOffset? currentDecidedAt, ReturnClaimStatus previousStatus, ReturnClaimStatus status, string? remotePackageState, DateTimeOffset? remoteDecidedAt,
        DateTimeOffset? approvedOnReadDay = null)
    {
        var packageState = status != ReturnClaimStatus.Rejected ? null
            : remotePackageState is null || !ReturnRejectedPackageStates.IsOpen(currentPackageState) && ReturnRejectedPackageStates.IsOpen(remotePackageState) ? currentPackageState
            : remotePackageState;
        var decidedAt = status == ReturnClaimStatus.Completed ? previousStatus is ReturnClaimStatus.Approved or ReturnClaimStatus.Completed ? currentDecidedAt
                : HepsiburadaFollowUpNote.IsUndecided(previousStatus) ? approvedOnReadDay : null
            : status is not (ReturnClaimStatus.Approved or ReturnClaimStatus.Rejected) ? null
            : remoteDecidedAt is { } remoteDate ? remoteDate.ToUniversalTime()
            : previousStatus == status ? currentDecidedAt
            : null;
        return (packageState, decidedAt);
    }

    // L92-2: Hepsiburada gives a paid (Refunded) claim no approval date. A claim still undecided at undecidedAt and found completed
    // by the read at readAt was approved between the two; when both fall on one Istanbul day, so does the approval. The instant kept
    // is the read's own (readAt), the first at which the panel knew: the hour is not the approval's, the day is. An earlier day, an
    // unknown undecidedAt or one after the read proves nothing (null).
    internal static DateTimeOffset? ApprovedOnReadDay(DateTimeOffset? undecidedAt, DateTimeOffset readAt) =>
        undecidedAt is { } waiting && waiting <= readAt && waiting >= ReturnQueryService.IstanbulDayStart(readAt) ? readAt.ToUniversalTime() : null;

    // The stored claim (before this read is applied) against the evidence that it was still undecided: Hepsiburada's own date of
    // the undecided state the panel holds (markedAwaitingActionDate and the like, LastRemoteModifiedAt), or the last open-return
    // follow-up that saw it waiting. The claim's UpdatedAt is no evidence: a read that changes nothing does not move it.
    private async Task<DateTimeOffset?> ApprovedOnReadDayAsync(Guid tenantId, Guid connectionId, ReturnClaim claim, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!HepsiburadaFollowUpNote.IsUndecided(claim.Status)
            || PlatformProfile.TryOf(await ConnectionPlatformCode(tenantId, connectionId, cancellationToken))?.PaidReturnApprovedOnUndecidedDay != true) return null;
        if (ApprovedOnReadDay(claim.LastRemoteModifiedAt, now) is { } dated) return dated;
        var note = await db.SyncCursors.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "RETURN_LIFECYCLE")
            .Select(x => x.OpaqueCursor)
            .FirstOrDefaultAsync(cancellationToken);
        return ApprovedOnReadDay(HepsiburadaFollowUpNote.UndecidedAt(note, claim.ExternalClaimId), now);
    }

    // Writes the exchange package a read names; true when something changed. A carrier field the read leaves out keeps
    // its stored value.
    internal static bool ApplyReplacementPackage(ReturnClaim claim, RemoteReplacementPackage replacement)
    {
        var link = SafeReturnTrackingLink(replacement.CargoTrackingLink);
        var (provider, tracking) = (replacement.CargoProviderName?.Trim(), replacement.CargoTrackingNumber?.Trim());
        var changed = false;
        if (claim.ReplacementPackageId != replacement.PackageId) { claim.ReplacementPackageId = replacement.PackageId; changed = true; }
        if (!string.IsNullOrEmpty(provider) && claim.ReplacementCargoProviderName != provider) { claim.ReplacementCargoProviderName = provider; changed = true; }
        if (!string.IsNullOrEmpty(tracking) && claim.ReplacementCargoTrackingNumber != tracking) { claim.ReplacementCargoTrackingNumber = tracking; changed = true; }
        if (link is not null && claim.ReplacementCargoTrackingLink != link) { claim.ReplacementCargoTrackingLink = link; changed = true; }
        return changed;
    }
}
