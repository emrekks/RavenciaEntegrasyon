namespace MarketplaceHub.Domain;

public enum ReturnClaimStatus
{
    Requested,
    AwaitingShipment,
    InTransit,
    ActionRequired,
    Approved,
    Rejected,
    Disputed,
    Completed,
    Cancelled,
    // A status word the panel does not know (MarketplaceReturnStatus): no actions, an issue is recorded, and the next
    // read that brings a known word settles it.
    Unknown,
    // The marketplace holds the return for its own check (Trendyol InAnalysis, WaitingFraudCheck): listed under "Askıda
    // İadeler", no actions; the marketplace's decision settles it.
    Suspended
}

public static class MarketplaceReturnStatus
{
    // The marketplaces' status words, written as Canonicalize compares them: letters and digits only, upper case.
    private static readonly IReadOnlyDictionary<string, ReturnClaimStatus> Words = new Dictionary<string, ReturnClaimStatus>(StringComparer.Ordinal)
    {
        // Trendyol Created, Hepsiburada NewRequest.
        // A Created claim with a cargo tracking link is on its way back (Canonicalize).
        ["CREATED"] = ReturnClaimStatus.Requested,
        ["NEWREQUEST"] = ReturnClaimStatus.Requested,
        // Waiting for the seller: Trendyol WaitingInAction, Hepsiburada AwaitingAction/
        // AwaitingPreApproval, n11 REQUESTED with a return shipment/PENDING/PENDED (N11ReturnMapper.ClaimStatus) and Pazarama 1 (both arrive
        // as WaitingInAction).
        // Shopify REQUESTED is a return the customer asked for that waits for the seller's approve or decline.
        ["AWAITINGPREAPPROVAL"] = ReturnClaimStatus.ActionRequired,
        ["WAITINGINACTION"] = ReturnClaimStatus.ActionRequired,
        ["AWAITINGACTION"] = ReturnClaimStatus.ActionRequired,
        ["WAITINGFORSELLERACTION"] = ReturnClaimStatus.ActionRequired,
        ["REQUESTED"] = ReturnClaimStatus.ActionRequired,
        // Trendyol checks the return itself: nothing waits for the seller.
        ["INANALYSIS"] = ReturnClaimStatus.Suspended,
        ["WAITINGFRAUDCHECK"] = ReturnClaimStatus.Suspended,
        ["WAITINGFORSHIPMENT"] = ReturnClaimStatus.AwaitingShipment,
        ["WAITINGINCARGO"] = ReturnClaimStatus.InTransit,
        ["INTRANSIT"] = ReturnClaimStatus.InTransit,
        ["RETURNINTRANSIT"] = ReturnClaimStatus.InTransit,
        ["SHIPPED"] = ReturnClaimStatus.InTransit,
        ["ACCEPTED"] = ReturnClaimStatus.Approved,
        ["APPROVED"] = ReturnClaimStatus.Approved,
        ["REJECTED"] = ReturnClaimStatus.Rejected,
        ["UNRESOLVED"] = ReturnClaimStatus.Disputed,
        ["INDISPUTE"] = ReturnClaimStatus.Disputed,
        ["DISPUTED"] = ReturnClaimStatus.Disputed,
        // n11 MANUAL_REFUND arrives as Refunded; PTT AVM returned lines are Completed.
        ["COMPLETED"] = ReturnClaimStatus.Completed,
        ["REFUNDED"] = ReturnClaimStatus.Completed,
        ["CANCELLED"] = ReturnClaimStatus.Cancelled,
        ["CANCELED"] = ReturnClaimStatus.Cancelled,
        // Shopify ReturnStatus (only Shopify reports these words for returns): OPEN is an approved return in progress,
        // CLOSED a finished one, DECLINED a refused request.
        ["OPEN"] = ReturnClaimStatus.Approved,
        ["CLOSED"] = ReturnClaimStatus.Completed,
        ["DECLINED"] = ReturnClaimStatus.Rejected
    };

    public static ReturnClaimStatus Canonicalize(string? rawStatus, string? cargoTrackingLink = null)
    {
        var normalized = string.Concat((rawStatus ?? string.Empty).Where(char.IsLetterOrDigit)).ToUpperInvariant();
        if (normalized == "CREATED" && !string.IsNullOrWhiteSpace(cargoTrackingLink)) return ReturnClaimStatus.InTransit;
        // Anything else (no status, a word not listed above) is unknown: unknown stays unknown, the claim offers no
        // Onayla/Reddet and the read records an issue (report item 9).
        return Words.TryGetValue(normalized, out var status) ? status : ReturnClaimStatus.Unknown;
    }

    /// <summary>
    /// The words Canonicalize reads as one of the given statuses (letters and digits only, upper case), for a database
    /// query that has to decide as Canonicalize does (AcceptedReturnPolicy). A Created claim with a cargo tracking link is
    /// not among them: it depends on the link.
    /// </summary>
    public static string[] WordsOf(params ReturnClaimStatus[] statuses) =>
        Words.Where(word => statuses.Contains(word.Value)).Select(word => word.Key).Order(StringComparer.Ordinal).ToArray();
}

public enum ReturnStockDispositionKind { Pass, Quarantine, Damaged, NotReceived }

public static class ReturnLineStatusPolicy
{
    // A line without a known status is treated as actionable so older rows keep working.
    public static bool IsActionable(string? rawStatus) =>
        string.IsNullOrWhiteSpace(rawStatus) || MarketplaceReturnStatus.Canonicalize(rawStatus) == ReturnClaimStatus.ActionRequired;

    // Trendyol looks at the return itself (InAnalysis, WaitingFraudCheck): the line takes no decision from the panel and the
    // status says nothing of a decision already sent.
    public static bool IsUnderMarketplaceReview(string? rawStatus) => MarketplaceReturnStatus.Canonicalize(rawStatus) == ReturnClaimStatus.Suspended;

    // The status word of a claim whose marketplace gives only its items' (Trendyol): the first item's that is not cancelled,
    // so one cancelled product does not cancel the others; cancelled only when every item is. No item: empty (unknown).
    public static string ClaimWord(IEnumerable<string> itemWords)
    {
        var words = itemWords.ToList();
        return words.Find(word => MarketplaceReturnStatus.Canonicalize(word) != ReturnClaimStatus.Cancelled) ?? words.FirstOrDefault() ?? "";
    }

    // Per-line statuses decide the claim while some line still waits for the seller, or else is under the marketplace's own
    // check (then the whole claim is Suspended); otherwise the claim-level status the marketplace reported stands, except for a claim whose lines were decided both ways: some approved, some
    // rejected (a Trendyol claim's status is its first item's, ClaimWord). It is approved in part, so it stays Approved (Completed
    // once the marketplace closed it) and its approved lines reach the invoice (InvoiceAdjustmentTracking).
    public static ReturnClaimStatus Resolve(ReturnClaimStatus claimLevel, IReadOnlyCollection<string?> lineStatuses)
    {
        var known = lineStatuses.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        if (known.Count == 0 || known.Count != lineStatuses.Count) return claimLevel;
        if (known.Any(x => MarketplaceReturnStatus.Canonicalize(x) == ReturnClaimStatus.ActionRequired)) return ReturnClaimStatus.ActionRequired;
        if (known.Any(IsUnderMarketplaceReview)) return ReturnClaimStatus.Suspended;
        return ReturnClaimPartialApprovalPolicy.IsMixed(known)
            ? claimLevel == ReturnClaimStatus.Completed ? ReturnClaimStatus.Completed : ReturnClaimStatus.Approved
            : claimLevel;
    }
}

/// <summary>
/// A claim whose lines were decided both ways (one approved, another rejected) is "Kısmen Onaylandı": it is stored as
/// Approved (or Completed) so its approved lines count as returned, and the screens show it as PARTIALLY_APPROVED.
/// </summary>
public static class ReturnClaimPartialApprovalPolicy
{
    public const string PartiallyApproved = "PARTIALLY_APPROVED";

    private static bool IsApprovedLine(string? rawStatus) =>
        !string.IsNullOrWhiteSpace(rawStatus) && MarketplaceReturnStatus.Canonicalize(rawStatus) is ReturnClaimStatus.Approved or ReturnClaimStatus.Completed;

    private static bool IsRejectedLine(string? rawStatus) =>
        !string.IsNullOrWhiteSpace(rawStatus) && MarketplaceReturnStatus.Canonicalize(rawStatus) == ReturnClaimStatus.Rejected;

    // At least one line approved and at least one rejected, by the lines' own statuses.
    public static bool IsMixed(IReadOnlyCollection<string?> lineStatuses) =>
        lineStatuses.Any(IsApprovedLine) && lineStatuses.Any(IsRejectedLine);

    // The status the screens show: PARTIALLY_APPROVED for an approved (or completed) claim with lines decided both ways,
    // otherwise the stored status as it is.
    public static bool IsPartiallyApproved(ReturnClaimStatus status, IReadOnlyCollection<string?> lineStatuses) =>
        status is ReturnClaimStatus.Approved or ReturnClaimStatus.Completed && IsMixed(lineStatuses);
}

// A decision covers the lines the seller chose (Trendyol decides per claim item); the claim's other lines stay
// open for their own decision. A decision recorded before its lines were kept (null) covers the whole claim.
public static class ReturnDecisionLinePolicy
{
    public static bool Overlaps(IReadOnlyCollection<Guid>? decisionLineIds, IReadOnlyCollection<Guid> lineIds) =>
        decisionLineIds is not { Count: > 0 } || decisionLineIds.Any(lineIds.Contains);

    // How the decision's own lines stand, when the marketplace reported each of them. Trendyol's claim status is its
    // first item's status, so the claim-level status (the fallback) can speak for a line the decision did not cover.
    public static ReturnClaimStatus Outcome(ReturnClaimStatus claimLevel, IReadOnlyCollection<string?> decisionLineStatuses)
    {
        if (decisionLineStatuses.Count == 0 || decisionLineStatuses.Any(string.IsNullOrWhiteSpace)) return claimLevel;
        var statuses = decisionLineStatuses.Select(status => MarketplaceReturnStatus.Canonicalize(status)).Distinct().ToList();
        if (statuses.Contains(ReturnClaimStatus.ActionRequired)) return ReturnClaimStatus.ActionRequired;
        if (statuses.Contains(ReturnClaimStatus.Suspended)) return ReturnClaimStatus.Suspended;
        return statuses.Count == 1 ? statuses[0] : claimLevel;
    }

    // Stock comes back only on an approved line: a line approved on its own takes stock while the claim's other lines
    // still wait. A line with its own status counts only when that status is approved or completed: a rejected, waiting,
    // still in transit, disputed or unknown line takes none even on an approved claim (Trendyol reports the claim as its
    // first item, so the claim's status does not speak for its other lines; scan 25 Nov 2026 C-1). Only a line without
    // its own status follows the claim.
    public static bool StockDispositionAllowed(ReturnClaimStatus claimStatus, string? lineRawStatus) =>
        string.IsNullOrWhiteSpace(lineRawStatus)
            ? claimStatus is ReturnClaimStatus.Approved or ReturnClaimStatus.Completed
            : MarketplaceReturnStatus.Canonicalize(lineRawStatus) is ReturnClaimStatus.Approved or ReturnClaimStatus.Completed;
}

public static class ReturnClaimStateMachine
{
    private static readonly IReadOnlyDictionary<ReturnClaimStatus, ReturnClaimStatus[]> Allowed =
        new Dictionary<ReturnClaimStatus, ReturnClaimStatus[]>
        {
            // A marketplace can accept and refund in one step (Hepsiburada lists the claim straight under Refunded),
            // so an open claim may close as Completed without passing through Approved.
            [ReturnClaimStatus.Requested] = [ReturnClaimStatus.AwaitingShipment, ReturnClaimStatus.InTransit, ReturnClaimStatus.ActionRequired,
                ReturnClaimStatus.Approved, ReturnClaimStatus.Rejected, ReturnClaimStatus.Cancelled, ReturnClaimStatus.Completed],
            [ReturnClaimStatus.AwaitingShipment] = [ReturnClaimStatus.InTransit, ReturnClaimStatus.ActionRequired, ReturnClaimStatus.Cancelled, ReturnClaimStatus.Completed],
            [ReturnClaimStatus.InTransit] = [ReturnClaimStatus.ActionRequired, ReturnClaimStatus.Approved, ReturnClaimStatus.Disputed, ReturnClaimStatus.Completed],
            [ReturnClaimStatus.ActionRequired] = [ReturnClaimStatus.AwaitingShipment, ReturnClaimStatus.Approved, ReturnClaimStatus.Rejected, ReturnClaimStatus.Disputed, ReturnClaimStatus.Completed],
            [ReturnClaimStatus.Approved] = [ReturnClaimStatus.Disputed, ReturnClaimStatus.Completed],
            [ReturnClaimStatus.Rejected] = [ReturnClaimStatus.Disputed, ReturnClaimStatus.Completed],
            [ReturnClaimStatus.Disputed] = [ReturnClaimStatus.Approved, ReturnClaimStatus.Rejected, ReturnClaimStatus.Completed],
            // An unknown status settles to whatever the next read knows.
            [ReturnClaimStatus.Unknown] = [ReturnClaimStatus.Requested, ReturnClaimStatus.AwaitingShipment, ReturnClaimStatus.InTransit,
                ReturnClaimStatus.ActionRequired, ReturnClaimStatus.Approved, ReturnClaimStatus.Rejected, ReturnClaimStatus.Disputed,
                ReturnClaimStatus.Completed, ReturnClaimStatus.Cancelled],
            // The marketplace's own check ends in whatever it decides, the seller's turn included.
            [ReturnClaimStatus.Suspended] = [ReturnClaimStatus.Requested, ReturnClaimStatus.AwaitingShipment, ReturnClaimStatus.InTransit,
                ReturnClaimStatus.ActionRequired, ReturnClaimStatus.Approved, ReturnClaimStatus.Rejected, ReturnClaimStatus.Disputed,
                ReturnClaimStatus.Completed, ReturnClaimStatus.Cancelled]
        };

    // An open claim the marketplace now reports with an unknown word becomes Unknown, so its buttons go away. A decided
    // claim (approved, rejected, completed, cancelled) keeps its known outcome; only the raw word is recorded.
    private static readonly ReturnClaimStatus[] OpenStatuses =
        [ReturnClaimStatus.Requested, ReturnClaimStatus.AwaitingShipment, ReturnClaimStatus.InTransit, ReturnClaimStatus.ActionRequired, ReturnClaimStatus.Disputed,
            ReturnClaimStatus.Suspended];

    public static bool CanTransition(ReturnClaimStatus current, ReturnClaimStatus next) =>
        current == next
        || next == ReturnClaimStatus.Unknown && OpenStatuses.Contains(current)
        // The marketplace may take any claim that is not closed into its own check, an approved or rejected one too.
        || next == ReturnClaimStatus.Suspended && current is not (ReturnClaimStatus.Completed or ReturnClaimStatus.Cancelled)
        || Allowed.TryGetValue(current, out var allowed) && allowed.Contains(next);

    // The marketplace decides a claim's outcome: a newer Approved, Rejected or
    // Completed applies even where the local workflow would not reach it (a
    // claim approved here and rejected there). Completed or cancelled claims
    // are not reopened.
    public static bool IsAuthoritativeRemoteOutcome(ReturnClaimStatus current, ReturnClaimStatus next) =>
        current != next
        && next is ReturnClaimStatus.Approved or ReturnClaimStatus.Rejected or ReturnClaimStatus.Completed
        && current is not (ReturnClaimStatus.Completed or ReturnClaimStatus.Cancelled);
}

public static class ReturnClaimDecisionPolicy
{
    // settledLineStatuses: the claim's other lines, decided earlier. A rejection of the last waiting lines of a claim
    // whose other lines were approved leaves it approved in part (Approved, shown as "Kısmen Onaylandı"), never
    // Rejected: those approved lines are returned and must reach the invoice.
    public static ReturnClaimStatus StatusAfterLineDecision(ReturnClaimStatus current, string action, int selectedLineCount, int totalLineCount, IReadOnlyCollection<string?>? settledLineStatuses = null)
    {
        if (totalLineCount <= 0 || selectedLineCount < totalLineCount) return current;
        var otherLinesApproved = settledLineStatuses?.Any(status => !string.IsNullOrWhiteSpace(status)
            && MarketplaceReturnStatus.Canonicalize(status) is ReturnClaimStatus.Approved or ReturnClaimStatus.Completed) == true;
        return action.Trim().ToUpperInvariant() switch
        {
            "APPROVE" => ReturnClaimStatus.Approved,
            "REJECT" => otherLinesApproved ? ReturnClaimStatus.Approved : ReturnClaimStatus.Rejected,
            "PREAPPROVAL_CONFIRM" => ReturnClaimStatus.AwaitingShipment,
            _ => current
        };
    }
}

/// <summary>
/// What the Hepsiburada customer asked for in a claim (Para İadesi or Değişim), read from the claim itself: a
/// "Return" claim asks for the money back; a "Change" or "RenewProduct" claim, or one naming the product wanted
/// instead (requestedProduct), asks for an exchange. Anything else is unknown (null) and the seller chooses.
/// </summary>
public static class ReturnCustomerRequestPolicy
{
    public const string Refund = "REFUND";
    public const string Change = "CHANGE";

    public static string? FromHepsiburada(string? claimType, bool hasRequestedProduct)
    {
        if (hasRequestedProduct) return Change;
        return claimType?.Trim().ToUpperInvariant() switch
        {
            "RETURN" => Refund,
            "CHANGE" or "RENEWPRODUCT" => Change,
            _ => null
        };
    }

    // Trendyol's claim reason code (customerClaimItemReason.code) for "Müşteri, yanlış ürünün değişimini istiyor": live
    // claim of order 1000000001 (12 Nov 2026), which the owner named an exchange (18 Nov 2026). The official reason list
    // (trendyol-api-son.md "İade Sebepleri") gives ids and names only, no codes.
    public const string TrendyolExchangeReasonCode = "WRONGCHANGEREQUEST";

    // A Trendyol exchange request is handled in Trendyol's seller panel ("Değişim Yap"), an action its API does not
    // document: approveClaimLineItems (PUT claims/{claimId}/items/approve) is documented for returns only
    // (trendyol-api-son.md "İade Siparişleri Onaylama"), so what it would do to an exchange is unknown and the panel never
    // sends it (owner's screenshot of 1000000001, 18 Nov 2026). The seller's issue (createClaimIssue) stays: Trendyol
    // reviews it, and its reasons name exchange cases (2101).
    public const string TrendyolExchangeApproveBlockedCode = "TRENDYOL_EXCHANGE_APPROVE_IN_SELLER_PANEL";
    public const string TrendyolExchangeApproveBlockedMessage = "Değişim talebi Trendyol satıcı panelinden “Değişim Yap” ile işlenir; panelden iade onayı gönderilmez.";

    public static bool ApprovalBlocked(string? platformCode, string? customerRequest) =>
        string.Equals(platformCode?.Trim(), "TRENDYOL", StringComparison.OrdinalIgnoreCase)
        && string.Equals(customerRequest?.Trim(), Change, StringComparison.OrdinalIgnoreCase);

    // An exchange made: the customer asked for one and the claim was closed by one (ResolvedWith CHANGE). On Trendyol it
    // comes only from the owner's mark (its claim names no exchange outcome; review, 18 Nov 2026), and Trendyol answers a
    // made exchange Rejected, so only a rejected claim changes how it shows (EXCHANGE_APPROVED, the approved tab); stock
    // may then still be taken in.
    public static bool ExchangeMade(string? customerRequest, string? resolvedWith) => customerRequest == Change && resolvedWith == Change;

    // The owner's own mark (ReturnClaim.ResolvedWithSource): "Değişim Onaylandı Olarak İşaretle", panel only.
    public const string ManualSource = "MANUAL";
    public const string ManualExchangeMarkNotAllowedCode = "RETURN_EXCHANGE_MARK_NOT_ALLOWED";

    // The mark is offered for a Trendyol exchange request Trendyol answered Rejected that carries no outcome yet.
    public static bool ManualExchangeMarkAllowed(string? platformCode, string? customerRequest, ReturnClaimStatus status, string? resolvedWith) =>
        ApprovalBlocked(platformCode, customerRequest) && status == ReturnClaimStatus.Rejected && resolvedWith is null;

    // The owner's mark stands only on a rejected claim: one Trendyol reopens or accepts loses it (the read reports it).
    // Under Trendyol's own check (Suspended) it waits for the outcome.
    public static bool ManualMarkLapses(string? source, ReturnClaimStatus status) => source == ManualSource && status is not (ReturnClaimStatus.Rejected or ReturnClaimStatus.Suspended);

    public static bool ShowsAsExchangeApproved(ReturnClaimStatus status, bool exchangeMade) => exchangeMade && status == ReturnClaimStatus.Rejected;

    // "Stoğa Ekle" (owner, 18 Nov 2026, decision B): an exchange made takes stock even though Trendyol answers it
    // Rejected; any other line keeps the stock rule (ReturnDecisionLinePolicy.StockDispositionAllowed). The invoice rule
    // never reads this (AcceptedReturnPolicy keeps its own rule).
    public static bool StockDispositionAllowed(ReturnClaimStatus claimStatus, string? lineRawStatus, bool exchangeMade) =>
        ShowsAsExchangeApproved(claimStatus, exchangeMade) || ReturnDecisionLinePolicy.StockDispositionAllowed(claimStatus, lineRawStatus);

    // Not while Trendyol checks the claim: a kept mark is no outcome until it decides.
    public static bool IsTrendyolExchangeMade(string? platformCode, string? customerRequest, string? resolvedWith, ReturnClaimStatus status) =>
        ApprovalBlocked(platformCode, customerRequest) && resolvedWith == Change && status != ReturnClaimStatus.Suspended;

    // What the Trendyol customer asked for: the live exchange reason code only. A replacement package may cover one item of
    // the claim, so it does not make the whole claim an exchange (review, 18 Nov 2026); anything else is unknown (null).
    public static string? FromTrendyol(string? reasonCode) =>
        string.Equals(reasonCode?.Trim(), TrendyolExchangeReasonCode, StringComparison.OrdinalIgnoreCase) ? Change : null;

    // The claim's raw status (upper case) when Hepsiburada closed it with a refund.
    public const string RefundedRawStatus = "REFUNDED";

    // Whether a claim's units count as returned (owner, 6 Nov 2026): decided by how the claim was closed, not by what was
    // requested. A Hepsiburada exchange request closed with a refund (raw status Refunded) is a return; one closed as an
    // exchange, or still open, changes nothing. Only Hepsiburada (ExchangeNoReturnPlatform) says how an exchange closed:
    // a Trendyol exchange request accepted may be a refund (48-hour auto-acceptance, an approval in Trendyol's panel), so
    // it counts as before; one Trendyol made comes back Rejected and a rejected claim never counts (review, 18 Nov 2026).
    // How the claim was closed decides first (scan 25 Nov 2026 C-2, as ExchangeInvoiceResendPolicy.ClosedAsExchange reads it):
    // a refunded claim is a return, a claim closed as an exchange (ResolvedWith CHANGE) is none and one closed with a
    // refund (ResolvedWith REFUND) is one; only a claim that does not say how it closed falls back to the request rule.
    // The database reads this rule from one expression (AcceptedReturnPolicy.CountsAsReturnInDatabase).
    public static bool CountsAsReturn(string? customerRequest, string? claimRawStatus, string? platformCode = ExchangeNoReturnPlatform, string? resolvedWith = null) =>
        string.Equals(claimRawStatus?.Trim(), RefundedRawStatus, StringComparison.OrdinalIgnoreCase)
        || resolvedWith != Change
            && (resolvedWith == Refund || customerRequest != Change || !string.Equals(platformCode, ExchangeNoReturnPlatform, StringComparison.OrdinalIgnoreCase));

    // The marketplace whose exchange claims take no units back (AcceptedReturnPolicy, the reports).
    public const string ExchangeNoReturnPlatform = "HEPSIBURADA";

    // The Hepsiburada approval choice (FinalizedWith) for the customer's request; null when it is unknown.
    public static string? FinalizedWith(string? customerRequest) => customerRequest switch
    {
        Refund => "Refund",
        Change => "Change",
        _ => null
    };

    // Owner, 1 Dec 2026: an exchange is offered only when the customer asked for one. A claim whose request is a refund
    // is approved as a refund; an unknown request keeps both choices (never inferred from a missing field).
    public static bool ExchangeApprovalRefused(string? customerRequest, string? finalizedWith) =>
        customerRequest == Refund && string.Equals(finalizedWith?.Trim(), "Change", StringComparison.Ordinal);

    public const string ExchangeNotRequestedCode = "HEPSIBURADA_EXCHANGE_NOT_REQUESTED";
    public const string ExchangeNotRequestedMessage = "Müşteri bu iadede para iadesi istedi; talep değişim olarak onaylanamaz.";

    // How Hepsiburada closed an approved claim, read from its finalizedWith ("Refund": ücret iadesi, "Change": yeni ürün
    // ile değişim; hepsiburada-api-son.md:26135). Anything else is unknown (null), never guessed.
    public static string? ResolvedWithFromHepsiburada(string? finalizedWith) => finalizedWith?.Trim().ToUpperInvariant() switch
    {
        "REFUND" => Refund,
        "CHANGE" => Change,
        _ => null
    };
}

/// <summary>
/// Owner decision (6 Nov 2026): when a Hepsiburada claim is closed as an exchange (yeni ürün ile değişim) for an order
/// whose invoice link was already delivered, the same invoice link is sent to Hepsiburada again (no new invoice, no
/// cancellation). Hepsiburada's own guide (Talep Önemli Bilgiler) asks for cancel + new invoice; the owner chose re-send.
/// Only a known exchange outcome counts: an approved (or completed) claim whose finalizedWith (or the panel's own
/// approval) says Change and that was not refunded. An open claim, a refund or an unknown outcome sends nothing.
/// </summary>
public static class ExchangeInvoiceResendPolicy
{
    public const string ResentCode = "HEPSIBURADA_EXCHANGE_INVOICE_RESENT";
    public const string PackageUnknownCode = "HEPSIBURADA_EXCHANGE_INVOICE_PACKAGE_UNKNOWN";
    public const string DeliveryDisabledCode = "HEPSIBURADA_EXCHANGE_INVOICE_DELIVERY_DISABLED";
    public const string FailedCode = "HEPSIBURADA_EXCHANGE_INVOICE_RESEND_FAILED";
    // The record closed because no re-send is due any more (the claim, the invoice or the order changed since).
    public const string NoLongerDueCode = "HEPSIBURADA_EXCHANGE_INVOICE_NO_LONGER_DUE";
    public const string JobKeyPrefix = "hb-exchange-invoice-resend:";

    // resolvedWith: the claim's own finalizedWith (ReturnClaim.ResolvedWith); panelApprovedWith: the FinalizedWith of the
    // panel's own approval of this claim that Hepsiburada confirmed, used only when the claim does not say.
    public static bool ClosedAsExchange(ReturnClaimStatus status, string? rawStatus, string? resolvedWith, string? panelApprovedWith)
    {
        if (status is not (ReturnClaimStatus.Approved or ReturnClaimStatus.Completed)) return false;
        if (string.Equals(rawStatus?.Trim(), ReturnCustomerRequestPolicy.RefundedRawStatus, StringComparison.OrdinalIgnoreCase)) return false;
        var outcome = resolvedWith ?? ReturnCustomerRequestPolicy.ResolvedWithFromHepsiburada(panelApprovedWith);
        return outcome == ReturnCustomerRequestPolicy.Change;
    }

    public static string JobKey(Guid claimId) => $"{JobKeyPrefix}{claimId:N}";
    public static string IssueKey(Guid claimId) => $"hb-exchange-invoice:{claimId:N}";

    // The package the same invoice goes to again. Hepsiburada's claim names no replacement package (the claim model has
    // no package field), so the replacement is never inferred: the invoice goes back to the package it was delivered to.
    // deliveredPackages: the packages the order's invoice link was confirmed on; claimPackages: the packages that hold
    // the claimed lines (empty when no allocation is stored). Null when the package is not known for certain.
    public static Guid? TargetPackage(IReadOnlyCollection<Guid> deliveredPackages, IReadOnlyCollection<Guid> claimPackages)
    {
        var candidates = claimPackages.Count > 0 ? deliveredPackages.Where(claimPackages.Contains).Distinct().ToList() : deliveredPackages.Distinct().ToList();
        return candidates.Count == 1 ? candidates[0] : null;
    }
}

public static class ReturnClaimStoragePolicy
{
    public static bool ShouldPersist(ReturnClaimStatus status) => status != ReturnClaimStatus.Cancelled;
}

public sealed class ReturnClaim : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid OrderId { get; set; }
    public required string ExternalClaimId { get; set; }
    public ReturnClaimStatus Status { get; set; }
    public required string RawStatus { get; set; }
    public string? CargoProviderName { get; set; }
    public string? CargoTrackingNumber { get; set; }
    public string? CargoTrackingLink { get; set; }
    public string? ReasonCode { get; set; }
    public string? ReasonText { get; set; }
    public DateTimeOffset? ActionDueAt { get; set; }
    // True when the marketplace sent no deadline and ActionDueAt was derived
    // from its usual rule (Trendyol: 48 hours after WaitingInAction, a week
    // after the claim); shown as an estimate, never as the marketplace's date.
    public bool ActionDueAtEstimated { get; set; }
    public DateTimeOffset? LastRemoteModifiedAt { get; set; }
    // Where a rejected return's package back to the customer stands (ReturnRejectedPackageStates). Only Trendyol
    // reports it (getClaims rejectedPackageInfo); null on the other marketplaces and on a claim not read since.
    public string? RejectedPackageState { get; set; }
    // When the marketplace approved or rejected the claim (its current outcome), as the marketplace itself dates it:
    // Trendyol claim item audits, Hepsiburada acceptedDate/rejectedDate, n11 approvedDate/deniedDate. Null when the
    // marketplace gave no date; never derived from a change time. A paid Hepsiburada claim has none: it is dated by the
    // read that found it paid only when the approval's Istanbul day is proven (ReturnIngestionService.ApprovedOnReadDay).
    public DateTimeOffset? DecidedAt { get; set; }
    // What the customer asked for (ReturnCustomerRequestPolicy: REFUND or CHANGE), read from the claim; only
    // Hepsiburada reports it. Null when the claim does not say (unknown, never guessed).
    public string? CustomerRequest { get; set; }
    // How the marketplace closed an approved claim (ReturnCustomerRequestPolicy: REFUND or CHANGE), from Hepsiburada's
    // finalizedWith. Null when the claim does not say (unknown, never guessed).
    public string? ResolvedWith { get; set; }
    // Where ResolvedWith came from when it is not the marketplace's own word: MANUAL (ReturnCustomerRequestPolicy.ManualSource),
    // the owner's "Değişim Onaylandı Olarak İşaretle" (18 Nov 2026). Null: the marketplace said it (or nothing is set).
    public string? ResolvedWithSource { get; set; }
    // The package Trendyol sends the customer for an exchange (getClaims replacementOutboundpackageinfo, "Değişim giden paket
    // bilgisi", trendyol-api-son.md:6850, :17450): its package id and carrier, kept once read (a read without it leaves them).
    // Null: Trendyol did not say (unknown, never "no package"). Listed under Siparişler › Yeniden Gönderimler.
    public string? ReplacementPackageId { get; set; }
    public string? ReplacementCargoProviderName { get; set; }
    public string? ReplacementCargoTrackingNumber { get; set; }
    public string? ReplacementCargoTrackingLink { get; set; }
    // Owner, 23 Nov 2026: the exchange package handed to the carrier by the owner's word (Siparişler › Yeniden Gönderimler,
    // "Kargoya Verildi Olarak İşaretle"): when he marked it, and its source MANUAL. Trendyol's claim names the package's
    // tracking number but no tracking link or status (live, 18 Nov 2026), so nothing else tells the panel it left. Null:
    // not marked (unknown, never "not shipped"). Panel only; nothing is sent to the marketplace.
    public DateTimeOffset? ReplacementShippedAt { get; set; }
    public string? ReplacementShippedSource { get; set; }
    // When the customer asked for the return, as the marketplace dates the claim: Trendyol claimDate, Hepsiburada
    // claimDate (Istanbul local), n11 requestDate, Pazarama refundDate, Shopify return createdAt. Null when the
    // marketplace gives none (PTT AVM) or the claim was not read again since the field came; never guessed.
    public DateTimeOffset? RequestedAt { get; set; }
    // The amount the marketplace says it refunded the customer for this claim (Hepsiburada claim refundAmount), in the
    // order's currency. Null while the marketplace has not reported one (a 0 before the refund is not a refund of 0).
    public decimal? RefundAmount { get; set; }
    // SIPARIS-STOK-9: what the Returns page sorts and counts by, kept with the claim so the database can page and count
    // its cards (ReturnCardColumns, filled on every save of the claim, its lines or its decisions). TabGroup: the tab of
    // the claim's (first) card; CardSplit: one line reads as accepted and another as still waiting, so the claim may be
    // two cards; ApprovedAt: an approved or completed claim's last successful approval, else its last change (null for
    // any other claim). All three null: not filled yet, and the page computes them as before.
    public string? TabGroup { get; set; }
    public bool? CardSplit { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; } = 1;
}

// Trendyol rejectedPackageInfo: the field is missing while no package back to the customer exists (NONE); a package
// without cargoTrackingLink has not left yet (the link comes once it is on its way); dontShipBack marks a package
// that is never sent back (reason 2013).
public static class ReturnRejectedPackageStates
{
    public const string None = "NONE";
    public const string AwaitingCargo = "AWAITING_CARGO";
    public const string Shipped = "SHIPPED";
    public const string DontShipBack = "DONT_SHIP_BACK";

    // Whether a later read can still change the state (the package may yet be created or leave).
    public static bool IsOpen(string? state) => state is null or None or AwaitingCargo;
}

public sealed class ReturnLine
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ClaimId { get; set; }
    public Guid OrderLineId { get; set; }
    public required string ExternalLineId { get; set; }
    public decimal Quantity { get; set; }
    // The marketplace's own per-line status (Trendyol claimItemStatus). One claim can mix lines that
    // are already accepted with lines that still wait for the seller.
    public string? RawStatus { get; set; }
    // How Trendyol settled the line (claimItems acceptDetail: SUPPLIER, DISPUTE or SYSTEM; note; resolved;
    // acceptedBySeller), read only. Null while the marketplace has not said.
    public string? AcceptDetail { get; set; }
    public string? MarketplaceNote { get; set; }
    public bool? Resolved { get; set; }
    public bool? AcceptedBySeller { get; set; }
}

public sealed class ReturnDecision
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ClaimId { get; set; }
    public required string Action { get; set; }
    public string? ReasonCode { get; set; }
    public string? Explanation { get; set; }
    public required string IdempotencyKey { get; set; }
    public required string Status { get; set; }
    public string? ExternalOperationId { get; set; }
    public string? ErrorCode { get; set; }
    public Guid ActorUserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    // The return lines the decision was sent for (ReturnDecisionLinePolicy); null on decisions made before they were kept.
    public Guid[]? ReturnLineIds { get; set; }
    // "Stoğa Ekle" chosen with an approval (ReturnPendingStockPolicy): the lines and units to put back, as JSON
    // [{"returnLineId":…,"quantity":…|null}] (null quantity: the whole line). Kept with the decision so a choice made
    // while the marketplace's answer is unclear is applied once the approval is confirmed. Null: no stock chosen.
    public string? StockLinesJson { get; set; }
    // PENDING until the approval is settled, then APPLIED (stock added) or DROPPED (rejected, failed, cancelled).
    public string? StockStatus { get; set; }
    public DateTimeOffset? StockSettledAt { get; set; }
}

public sealed record ReturnPendingStockLine(Guid ReturnLineId, decimal? Quantity);

public enum ReturnPendingStockVerdict { Wait, Apply, Drop }

// What a decision's pending "Stoğa Ekle" does once the marketplace has spoken. Stock comes back exactly when the line
// is approved (ReturnDecisionLinePolicy.StockDispositionAllowed), whether the approval came from the panel's own call
// or from the marketplace approving the claim itself; a rejected or cancelled line, or a decision the marketplace refused,
// drops the choice. Anything else waits for the next read of the claim, also a decision that only looked not applied two
// minutes after it was sent (NotAppliedCode): the approval may still show.
public static class ReturnPendingStockPolicy
{
    public const string Pending = "PENDING";
    public const string Applied = "APPLIED";
    public const string Dropped = "DROPPED";

    public const string NotAppliedCode = "EXTERNAL_EFFECT_NOT_APPLIED";
    public const string UnresolvedCode = "EXTERNAL_EFFECT_UNRESOLVED";

    // The decision codes that still let a later claim read confirm the approval (ReconciledReturnDecision).
    public static bool DecisionStillOpen(string decisionStatus, string? errorCode) =>
        decisionStatus is "PENDING" or "SUBMITTED" or "SUCCEEDED" or "MANUAL_REVIEW"
        || decisionStatus == "FAILED" && errorCode is UnresolvedCode or NotAppliedCode;

    public static ReturnPendingStockVerdict Settle(string decisionStatus, string? decisionErrorCode, ReturnClaimStatus claimStatus, string? lineRawStatus)
    {
        if (!DecisionStillOpen(decisionStatus, decisionErrorCode)) return ReturnPendingStockVerdict.Drop;
        if (claimStatus == ReturnClaimStatus.Cancelled) return ReturnPendingStockVerdict.Drop;
        if (ReturnDecisionLinePolicy.StockDispositionAllowed(claimStatus, lineRawStatus)) return ReturnPendingStockVerdict.Apply;
        var line = string.IsNullOrWhiteSpace(lineRawStatus) ? claimStatus : MarketplaceReturnStatus.Canonicalize(lineRawStatus);
        return line is ReturnClaimStatus.Rejected or ReturnClaimStatus.Cancelled ? ReturnPendingStockVerdict.Drop : ReturnPendingStockVerdict.Wait;
    }
}

public sealed class ReturnEvidence
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ClaimId { get; set; }
    public Guid DecisionId { get; set; }
    public Guid FileAssetId { get; set; }
    public required string EvidenceKind { get; set; }
    public required string Checksum { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class ReturnStockDisposition
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ClaimId { get; set; }
    public Guid ReturnLineId { get; set; }
    public Guid InventoryItemId { get; set; }
    public ReturnStockDispositionKind Disposition { get; set; }
    public decimal Quantity { get; set; }
    public required string IdempotencyKey { get; set; }
    public required string Reason { get; set; }
    public Guid ActorUserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
