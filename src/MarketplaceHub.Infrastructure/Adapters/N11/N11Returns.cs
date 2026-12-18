using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Adapters.N11;

// Returns: SOAP ReturnService (https://api.n11.com/ws/ReturnService.wsdl). Each n11 claim covers
// one product of an order and names the product, not the order line; the processor resolves
// the order line from the stored order line snapshots (productId).
public sealed partial class N11HttpClient : IReturnPort
{
    private const string ReturnService = "ws/returnService/";

    public async Task<AdapterResult<AdapterPageResult<RemoteReturnClaim>>> PollAsync(AdapterContext context, ReturnPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken)
    {
        if (window.ModifiedAfter is not { } start || window.ModifiedBefore is not { } end || end <= start)
            return Failure<AdapterPageResult<RemoteReturnClaim>>(AdapterErrorClass.Validation, "N11_RETURN_WINDOW_INVALID", "N11 iadeleri başlangıcı ve bitişi belli bir tarih aralığıyla sorgulanır.", HttpStatusCode.BadRequest);
        var pageNumber = int.TryParse(page.Cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
        var account = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (account is null) return CredentialMissing<AdapterPageResult<RemoteReturnClaim>>();
        var listed = await SendSoapAsync(account, ReturnService, "ClaimReturnList", ClaimReturnListBody(start, end, pageNumber), cancellationToken);
        if (!listed.IsSuccess) return AdapterResult<AdapterPageResult<RemoteReturnClaim>>.Failure(listed.Error!, listed.RateLimit);
        return AdapterResult<AdapterPageResult<RemoteReturnClaim>>.Success(N11ReturnMapper.Page(listed.Value!, pageNumber));
    }

    // ClaimReturnList searches by request date; "ALL" covers every claim state. The WSDL types the
    // period as plain strings; n11's SOAP services use dd/MM/yyyy dates (Turkey time).
    // C9: sender defaults to SELLER, which hides n11depom returns; ALL reads both. It closes searchData, as in the
    // WSDL order (status, executer, searchInfoType, searchQuery, period, sender).
    internal static string ClaimReturnListBody(DateTimeOffset start, DateTimeOffset end, int page) =>
        "<searchData>" + SoapElement("status", "ALL")
        + "<period>" + SoapElement("startDate", TurkeyDate(start)) + SoapElement("endDate", TurkeyDate(end)) + "</period>"
        + SoapElement("sender", "ALL") + "</searchData>"
        + "<pagingData>" + SoapElement("currentPage", page.ToString(CultureInfo.InvariantCulture)) + "</pagingData>";

    internal static string TurkeyDate(DateTimeOffset value) =>
        TurkeyTime.FormatWithZoneRules(value, "dd/MM/yyyy");

    // Explicit: IOrderPort.GetAsync has the same parameters on this class.
    Task<AdapterResult<RemoteReturnClaim>> IReturnPort.GetAsync(AdapterContext context, string externalReturnId, CancellationToken cancellationToken) =>
        Task.FromResult(Failure<RemoteReturnClaim>(AdapterErrorClass.NotSupported, "N11_RETURN_DETAIL_UNSUPPORTED", "N11 tek iade okuma servisi sunmuyor; iadeler liste taramasıyla güncellenir.", HttpStatusCode.NotImplemented));

    public async Task<AdapterResult<IReadOnlyList<ReturnIssueReason>>> IssueReasonsAsync(AdapterContext context, CancellationToken cancellationToken)
    {
        var account = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (account is null) return CredentialMissing<IReadOnlyList<ReturnIssueReason>>();
        var reasons = await SendSoapAsync(account, ReturnService, "ClaimReturnDenyReasonTypes", "", cancellationToken);
        if (!reasons.IsSuccess) return AdapterResult<IReadOnlyList<ReturnIssueReason>>.Failure(reasons.Error!, reasons.RateLimit);
        return AdapterResult<IReadOnlyList<ReturnIssueReason>>.Success(DenyReasons(reasons.Value!));
    }

    // C34: the WSDL wraps each reason as <list><denyReasonTypeData><id/><value/></denyReasonTypeData></list>;
    // production answers a flat repeated <list><id/><value/></list>. Both are read.
    internal static IReadOnlyList<ReturnIssueReason> DenyReasons(XElement response)
    {
        var wrapped = response.Descendants().Where(x => x.Name.LocalName == "denyReasonTypeData").ToList();
        var entries = wrapped.Count > 0
            ? wrapped
            : response.Descendants().Where(x => x.Name.LocalName == "list" && x.Elements().Any(child => child.Name.LocalName == "id")).ToList();
        return entries
            .Select(x => (Id: Child(x, "id"), Name: Child(x, "value")))
            .Where(x => x.Id is not null && x.Name is not null)
            .Select(x => new ReturnIssueReason(x.Id!, x.Name!, false))
            .ToList();
    }

    // Approve is sent as ClaimReturnApprove, deny as ClaimReturnDeny (N11ReturnDenyRule): never CAMPAIGN, which n11
    // turns into an approval once the seller ships with the campaign code. Both are only sent from a user's decision.
    public async Task<AdapterResult<ReturnActionResult>> ExecuteAsync(AdapterContext context, ReturnActionCommand command, CancellationToken cancellationToken)
    {
        var deny = string.Equals(command.Action, "REJECT", StringComparison.OrdinalIgnoreCase);
        if (!deny && !string.Equals(command.Action, "APPROVE", StringComparison.OrdinalIgnoreCase))
            return Failure<ReturnActionResult>(AdapterErrorClass.NotSupported, "N11_RETURN_ACTION_UNSUPPORTED", "N11 iadesine yalnız onay veya ret gönderilir.", HttpStatusCode.NotImplemented);
        if (!long.TryParse(command.ExternalClaimId, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            return Failure<ReturnActionResult>(AdapterErrorClass.Validation, "N11_RETURN_ID_INVALID", "N11 iade numarası geçersiz.", HttpStatusCode.BadRequest);
        if (deny && N11ReturnDenyRule.Problem(command.ReasonCode, command.Explanation, command.ReturnShipment?.ShipmentCompanyId, command.ReturnShipment?.TrackingNumber) is { } problem)
            return Failure<ReturnActionResult>(AdapterErrorClass.Validation, "N11_RETURN_DENY_INVALID", problem, HttpStatusCode.BadRequest);
        var account = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (account is null) return CredentialMissing<ReturnActionResult>();
        if (WriteBlocked<ReturnActionResult>(account, deny ? "iade reddi" : "iade onayı") is { } blocked) return blocked;
        var sent = deny
            ? await SendSoapAsync(account, ReturnService, "ClaimReturnDeny", ClaimReturnDenyBody(command), cancellationToken)
            : await SendSoapAsync(account, ReturnService, "ClaimReturnApprove", ClaimReturnApproveBody(command.ExternalClaimId), cancellationToken);
        return sent.IsSuccess
            ? AdapterResult<ReturnActionResult>.Success(new(command.ExternalClaimId, deny ? "Rejected" : "APPROVED", null))
            : AdapterResult<ReturnActionResult>.Failure(sent.Error!, sent.RateLimit);
    }

    // ClaimReturnApprove takes the claim id only ("Tüm request parametreleri zorunludur", iade-talepleri-servisi, read
    // 9 Dec 2026). Before 9 Dec 2026 an empty <splitQuantity/> went with it; the page names no such parameter, so it is no
    // longer sent. The page's own sample names the id claimCancelId; its table, followed here, says claimReturnId.
    internal static string ClaimReturnApproveBody(string claimReturnId) => SoapElement("claimReturnId", claimReturnId);

    // ClaimReturnDeny body in the order of n11's example. Reason 41 (the product did not reach the store) leaves the
    // return shipment empty; every other reason sends CUSTOM with the carrier and tracking number of the shipment back.
    internal static string ClaimReturnDenyBody(ReturnActionCommand command)
    {
        var shipment = N11ReturnDenyRule.NeedsReturnShipment(command.ReasonCode) ? command.ReturnShipment : null;
        return SoapElement("claimReturnId", command.ExternalClaimId)
            + SoapElement("denyReasonId", command.ReasonCode?.Trim())
            + SoapElement("denyReasonNote", command.Explanation?.Trim())
            + SoapElement("returnShipmentType", shipment is null ? "" : N11ReturnDenyRule.CustomShipment)
            + SoapElement("shipmentCompanyId", shipment?.ShipmentCompanyId?.Trim())
            + SoapElement("trackingNumber", shipment?.TrackingNumber?.Trim())
            + SoapElement("deliveryReceiptNumber", shipment?.DeliveryReceiptNumber?.Trim())
            + SoapElement("imageFirstUrl", "") + SoapElement("imageSecondUrl", "") + SoapElement("imageThirdUrl", "") + SoapElement("videoUrl", "");
    }

    // ShipmentCompanyService GetShipmentCompanies: the carriers a denial's return shipment can name. The portal does not
    // document the answer; each company is read from an element that carries an id and a name (or shortName).
    public async Task<AdapterResult<IReadOnlyList<ReturnShipmentCompany>>> ReturnShipmentCompaniesAsync(AdapterContext context, CancellationToken cancellationToken)
    {
        var account = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (account is null) return CredentialMissing<IReadOnlyList<ReturnShipmentCompany>>();
        var companies = await SendSoapAsync(account, "ws/shipmentCompanyService/", "GetShipmentCompanies", "", cancellationToken);
        if (!companies.IsSuccess) return AdapterResult<IReadOnlyList<ReturnShipmentCompany>>.Failure(companies.Error!, companies.RateLimit);
        return AdapterResult<IReadOnlyList<ReturnShipmentCompany>>.Success(ShipmentCompanies(companies.Value!));
    }

    internal static IReadOnlyList<ReturnShipmentCompany> ShipmentCompanies(XElement response) =>
        response.Descendants()
            .Where(x => x.Elements().Any(child => child.Name.LocalName == "id") && x.Elements().Any(child => child.Name.LocalName is "name" or "shortName"))
            .Select(x => (Id: Child(x, "id"), Name: Child(x, "name") ?? Child(x, "shortName")))
            .Where(x => x.Id is not null && x.Name is not null)
            .GroupBy(x => x.Id!, StringComparer.Ordinal)
            .Select(x => new ReturnShipmentCompany(x.Key, x.First().Name!))
            .OrderBy(x => x.Name, StringComparer.Create(CultureInfo.GetCultureInfo("tr-TR"), false))
            .ToList();
}

public static class N11ReturnMapper
{
    public static AdapterPageResult<RemoteReturnClaim> Page(XElement response, int pageNumber)
    {
        var claims = new List<RemoteReturnClaim>();
        var issues = new List<AdapterPageIssue>();
        foreach (var element in response.Descendants().Where(x => x.Name.LocalName == "claimReturn"))
        {
            var claim = Claim(element);
            if (claim is null) issues.Add(new(MarketplaceHub.Application.ReturnQuarantinePolicy.ClaimWithoutOrder, N11HttpClient.Child(element, "claimReturnId") ?? "unknown", "N11 iadesi atlandı: iade veya sipariş numarası yok."));
            else claims.Add(claim);
        }
        // The docs show pagingData at the top of the answer and, in their second sample, inside claimReturnList: it is read
        // wherever it is (before 6 Dec 2026 only at the top, so a nested one read as "one page" and every claim past the
        // first 20 of a window was never read). With no page count the walk goes on while a page comes back full (n11's
        // fixed 20), like the order pages (B-2: no page count is not "last page"); ReturnPageGuard caps the walk.
        var paging = response.Descendants().FirstOrDefault(x => x.Name.LocalName == "pagingData" && x.Elements().Any(child => child.Name.LocalName == "pageCount"));
        var rows = claims.Count + issues.Count;
        var counted = int.TryParse(N11HttpClient.Child(paging, "pageCount"), NumberStyles.None, CultureInfo.InvariantCulture, out var pageCount);
        var hasMore = rows > 0 && (counted ? pageNumber + 1 < pageCount : rows >= ClaimPageSize);
        // TotalCount says the walk follows n11's own page count (the claim total, or the pages times 20 when no total is
        // given); null: the count is unknown, so a page that repeats the previous one is the end of the list (SyncN11Returns).
        int? total = !counted ? null
            : int.TryParse(N11HttpClient.Child(paging, "totalCount"), NumberStyles.None, CultureInfo.InvariantCulture, out var totalCount) ? totalCount : pageCount * ClaimPageSize;
        return new(claims, hasMore ? (pageNumber + 1).ToString(CultureInfo.InvariantCulture) : null, hasMore, total, issues);
    }

    // ClaimReturnList pages are 20 claims, fixed by n11 (iade-talepleri-servisi).
    internal const int ClaimPageSize = 20;

    public static RemoteReturnClaim? Claim(XElement element)
    {
        var claimId = N11HttpClient.Child(element, "claimReturnId");
        var orderNumber = N11HttpClient.Child(element, "orderNumber");
        if (claimId is null || orderNumber is null) return null;
        var rawStatus = N11HttpClient.Child(element, "status") ?? "";
        // No quantity is unknown (0), not 1: the processor takes 1 only for an order line of one unit, otherwise it
        // records "adet bilinmiyor" (report item 10).
        var quantity = RemoteJson.ParseDecimal(N11HttpClient.Child(element, "quantity")) is > 0 and var parsed ? parsed : 0m;
        var dates = new[] { "requestDate", "pendingRequestDate", "pendedDate", "approvedDate", "deniedDate", "cancelledDate" }
            .Select(name => Date(N11HttpClient.Child(element, name)))
            .Where(x => x is not null)
            .Select(x => x!.Value)
            .ToList();
        var requested = Date(N11HttpClient.Child(element, "requestDate"));
        var trackingNumber = N11HttpClient.Child(element, "trackingNumber");
        var status = ClaimStatus(rawStatus, trackingNumber);
        var raw = JsonSerializer.Serialize(element.Elements().GroupBy(x => x.Name.LocalName).ToDictionary(x => x.Key, x => x.First().Value.Trim()));
        return new RemoteReturnClaim(
            claimId,
            orderNumber,
            status,
            N11HttpClient.Child(element, "returnReasonType"),
            N11HttpClient.Child(element, "returnReasonDescription"),
            null,
            dates.Count > 0 ? dates.Max() : null,
            [new RemoteReturnLine(claimId, "", quantity, RawStatus: status, ProductCode: N11HttpClient.Child(element, "productId"))],
            raw,
            N11HttpClient.Child(element, "shipmentCompany"),
            trackingNumber,
            null,
            requested,
            // n11 dates the decision itself (approvedDate/deniedDate), often as a plain Turkey day.
            DecidedAt: rawStatus.Trim().ToUpperInvariant() switch
            {
                "APPROVED" => Date(N11HttpClient.Child(element, "approvedDate")),
                "DENIED" => Date(N11HttpClient.Child(element, "deniedDate")),
                _ => null
            },
            RequestedAt: requested);
    }

    // n11 claim states (iade-talepleri-servisi's full list), named as the shared return status canonicalizer understands them.
    // REQUESTED is "İade Talebi Geldi". With the buyer's return shipment it waits for the seller's Onayla/Ret/Erteleme in
    // n11's "Onay Bekleyenler", like PENDING/PENDED (owner, 9 Dec 2026, order 291859426420, which carried a trackingNumber).
    // Without one (no return trackingNumber yet) it is only a request: n11's panel shows it as "Talep Oluşturuldu" (owner,
    // 18 Dec 2026, claim 28671165 of order 225433966425, no shipment), so it reads as Created and moves to "Aksiyon
    // Bekleyen" once n11 reports the shipment. The docs name no field for this; the tracking number is the only difference
    // the claims carried. APPROVAL_WAITING is a filter n11 never answers with; it is mapped all the same.
    // Any other word stays unknown; one the shared canonicalizer would read as a known word is marked as n11's, so an
    // undocumented n11 state never passes for another marketplace's word.
    public static string ClaimStatus(string n11Status, string? trackingNumber) =>
        string.Equals(n11Status.Trim(), "REQUESTED", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(trackingNumber)
            ? "Created"
            : CanonicalStatus(n11Status);

    public static string CanonicalStatus(string n11Status) => n11Status.Trim().ToUpperInvariant() switch
    {
        "REQUESTED" or "APPROVAL_WAITING" or "PENDING" or "PENDED" => "WaitingInAction",
        "APPROVED" => "Accepted",
        "DENIED" => "Rejected",
        "CANCELLED" => "Cancelled",
        "MANUAL_REFUND" => "Refunded",
        var other => MarketplaceReturnStatus.Canonicalize(other) == ReturnClaimStatus.Unknown ? other : "N11:" + other
    };

    // xs:date answers usually come as yyyy-MM-dd (sometimes with an offset); dd/MM/yyyy is accepted too.
    // A value without an offset is Turkey time, as n11's SOAP services use it.
    internal static DateTimeOffset? Date(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        string[] withOffset = ["yyyy-MM-ddzzz", "yyyy-MM-ddTHH:mm:sszzz"];
        if (DateTimeOffset.TryParseExact(text, withOffset, CultureInfo.InvariantCulture, DateTimeStyles.None, out var offsetValue)) return offsetValue.ToUniversalTime();
        string[] turkeyTime = ["yyyy-MM-dd", "yyyy-MM-ddTHH:mm:ss", "dd/MM/yyyy", "dd/MM/yyyy HH:mm"];
        return DateTime.TryParseExact(text, turkeyTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)
            ? TurkeyTime.FromLocal(local)
            : null;
    }
}
