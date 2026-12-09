using System.Globalization;
using System.Net;
using System.Text.Json;
using MarketplaceHub.Application;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Adapters.Pazarama;

// Return reads (phase 7, read side). POST order/getRefund lists refund requests by request date and
// status; each refund names the order (orderNumber) and the product (productCode = barcode), not the
// order line, so the processor resolves the line from the stored order lines. Approving or rejecting
// (order/updateRefund) comes with the write side of this phase.
public sealed partial class PazaramaHttpClient : IReturnPort
{
    internal const string Refunds = "order/getRefund";
    internal const int RefundPageSize = 100;

    public async Task<AdapterResult<AdapterPageResult<RemoteReturnClaim>>> PollAsync(AdapterContext context, ReturnPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken)
    {
        if (window.ModifiedAfter is not { } start || window.ModifiedBefore is not { } end || end <= start || end - start > TimeSpan.FromDays(31))
            return Failure<AdapterPageResult<RemoteReturnClaim>>(AdapterErrorClass.Validation, "PAZARAMA_RETURN_WINDOW_INVALID",
                "Pazarama iadeleri en fazla bir aylık, başlangıcı ve bitişi belli bir tarih aralığıyla sorgulanabilir.",
                HttpStatusCode.UnprocessableEntity);
        var pageNumber = int.TryParse(page.Cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0 ? parsed : 1;
        var account = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (account is null) return CredentialMissing<AdapterPageResult<RemoteReturnClaim>>();
        var size = Math.Clamp(page.Limit, 1, RefundPageSize);
        var result = await SendAsync(account, HttpMethod.Post, Refunds, cancellationToken, Json(RefundBody(start, end, pageNumber, size)));
        if (!result.IsSuccess) return AdapterResult<AdapterPageResult<RemoteReturnClaim>>.Failure(result.Error!, result.RateLimit);
        using var document = result.Value!;
        // What a refund row carries beyond the documented fields, read by read: on 6 Nov 2026 the only refund
        // (674000001) stayed refundStatus 1 with the same return cargo code from the request until after the parcel
        // reached the seller, and the raw row is not stored. These lines show whether Pazarama sends anything that
        // tells "requested", "on its way" and "arrived" apart (no customer data: names, phones, addresses left out).
        if (PazaramaReturnMapper.RowShapes(document.RootElement) is { Length: > 0 } shapes)
            logger.LogInformation("Pazarama refund rows. ConnectionId: {ConnectionId}, Rows: {Rows}", account.Connection.Id, shapes);
        try { return AdapterResult<AdapterPageResult<RemoteReturnClaim>>.Success(PazaramaReturnMapper.Page(document.RootElement, pageNumber, timeProvider.GetUtcNow(), size), result.RateLimit); }
        catch (JsonException)
        {
            return Failure<AdapterPageResult<RemoteReturnClaim>>(AdapterErrorClass.ContractViolation, "PAZARAMA_RETURN_CONTRACT_INVALID", "Pazarama iade yanıtı beklenen yapıda değil.", HttpStatusCode.BadGateway);
        }
    }

    // Dates go as plain days in Turkey time; the end day is sent as the day after so the last day is covered.
    internal static object RefundBody(DateTimeOffset start, DateTimeOffset end, int page, int size) => new
    {
        pageSize = size,
        pageNumber = page,
        requestStartDate = Day(start.ToOffset(TurkeyTime.Offset).Date),
        requestEndDate = Day(end.ToOffset(TurkeyTime.Offset).Date.AddDays(1))
    };

    // Explicit: IOrderPort.GetAsync has the same parameters on this class.
    Task<AdapterResult<RemoteReturnClaim>> IReturnPort.GetAsync(AdapterContext context, string externalReturnId, CancellationToken cancellationToken) =>
        Task.FromResult(Failure<RemoteReturnClaim>(AdapterErrorClass.NotSupported, "PAZARAMA_RETURN_DETAIL_UNSUPPORTED", "Pazarama tek iade okuma servisi sunmuyor; iadeler liste taramasıyla güncellenir.", HttpStatusCode.NotImplemented));

    // The documented reasons for rejecting a refund (RefundRejectType).
    public Task<AdapterResult<IReadOnlyList<ReturnIssueReason>>> IssueReasonsAsync(AdapterContext context, CancellationToken cancellationToken) =>
        Task.FromResult(AdapterResult<IReadOnlyList<ReturnIssueReason>>.Success(PazaramaReturnMapper.RejectReasons));

    internal const string UpdateRefund = "order/updateRefund";

    // Approve and reject go to POST order/updateRefund with the refund id. A rejection carries the reason
    // (RefundRejectType 1-12), the explanation and up to three photos; sending a refund to review is not
    // offered from the panel.
    public async Task<AdapterResult<ReturnActionResult>> ExecuteAsync(AdapterContext context, ReturnActionCommand command, CancellationToken cancellationToken)
    {
        var action = command.Action.Trim().ToUpperInvariant();
        if (action is not ("APPROVE" or "REJECT"))
            return NotSupported<ReturnActionResult>("PAZARAMA_RETURN_ACTION_UNSUPPORTED", "Pazarama iadesi panelden yalnız onaylanabilir veya reddedilebilir; incelemeye gönderme için Pazarama satıcı panelini kullanın.");
        var request = PazaramaReturnMapper.ActionBody(command);
        if (request.Error is not null)
            return Failure<ReturnActionResult>(AdapterErrorClass.Validation, "PAZARAMA_RETURN_ACTION_INVALID", request.Error, HttpStatusCode.UnprocessableEntity);
        var account = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (account is null) return CredentialMissing<ReturnActionResult>();
        if (WriteBlocked<ReturnActionResult>(account, action == "APPROVE" ? "iade onayı" : "iade reddi") is { } blocked) return blocked;

        var result = await SendAsync(account, HttpMethod.Post, UpdateRefund, cancellationToken, Json(request.Body!));
        if (!result.IsSuccess) return AdapterResult<ReturnActionResult>.Failure(result.Error!, result.RateLimit);
        result.Value!.Dispose();
        return AdapterResult<ReturnActionResult>.Success(new(command.ExternalClaimId, action == "APPROVE" ? "APPROVED" : "REJECTED", null), result.RateLimit);
    }
}

public static class PazaramaReturnMapper
{
    // Pazarama has no endpoint that lists rejection reasons; RefundRejectType is a documented enum (checked 20 Oct 2026):
    // https://isortagim.pazarama.com/auth/integration/iade-durum-guncelleme
    // Every reason needs photos except "return package was empty" (10) and "never reached me" (11):
    // https://isortagim.pazarama.com/auth/integration/apiye-incelemeye-gonder-gorsel-ekleme
    public static readonly IReadOnlyList<ReturnIssueReason> RejectReasons =
    [
        new("1", "Gelen ürün bana ait değil", true), new("2", "Gelen ürün defolu/zarar görmüş", true), new("3", "Gelen ürün adedi eksik", true),
        new("4", "Gelen ürün yanlış", true), new("5", "Gelen ürün kullanılmış", true), new("6", "Gelen ürün sahte", true),
        new("7", "Gelen ürünün parçası/aksesuarı eksik", true), new("8", "Gönderdiğim ürün kusurlu değil", true), new("9", "Gönderdiğim ürün yanlış değil", true),
        new("10", "İade paketi boş geldi", false), new("11", "İade paketi elime ulaşmadı", false), new("12", "Diğer", true)
    ];

    public const int MaxEvidenceFiles = 3;
    public const int MaxEvidenceBytes = 5 * 1024 * 1024;

    public sealed record ActionRequest(object? Body, string? Error);

    // The updateRefund body, or the reason it cannot be sent.
    public static ActionRequest ActionBody(ReturnActionCommand command)
    {
        var refundId = command.ExternalClaimId?.Trim();
        if (string.IsNullOrWhiteSpace(refundId) || !Guid.TryParse(refundId, out var id))
            return new(null, "Pazarama iade numarası (refundId) geçersiz.");
        if (string.Equals(command.Action, "APPROVE", StringComparison.OrdinalIgnoreCase))
            return new(new { refundId = id.ToString(), status = 2 }, null);

        if (!int.TryParse(command.ReasonCode, NumberStyles.None, CultureInfo.InvariantCulture, out var reason) || RejectReasons.All(x => x.Id != reason.ToString(CultureInfo.InvariantCulture)))
            return new(null, "İade reddi için Pazarama'nın 1-12 arası red gerekçelerinden biri seçilmelidir.");
        if (string.IsNullOrWhiteSpace(command.Explanation))
            return new(null, "İade reddi için açıklama zorunludur.");
        var files = command.EvidenceFiles ?? [];
        if (files.Count > MaxEvidenceFiles)
            return new(null, $"Pazarama en fazla {MaxEvidenceFiles} görsel kabul eder.");
        if (files.Any(file => file.Content.Length == 0 || file.Content.Length > MaxEvidenceBytes))
            return new(null, "Görsellerin her biri en fazla 5 MB olmalıdır.");
        if (files.Any(file => !file.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)))
            return new(null, "Pazarama yalnız görsel dosyaları kabul eder.");
        if (files.Count == 0 && RejectReasons.First(x => x.Id == reason.ToString(CultureInfo.InvariantCulture)).EvidenceRequired)
            return new(null, "Bu red gerekçesi için en az bir görsel eklenmelidir.");
        return new(new
        {
            refundId = id.ToString(),
            status = 3,
            refundRejectType = reason,
            documentObjects = files.Select(file => new { name = file.FileName, bytes = Convert.ToBase64String(file.Content) }).ToArray(),
            description = command.Explanation.Trim()
        }, null);
    }

    // data.refundList is the page, data.responsePage {pageIndex,totalPages,totalCount} the position.
    // pageSize is the request's own: a page without totalPages is unknown, not the last one (B-2); it is followed while
    // it comes back full.
    public static AdapterPageResult<RemoteReturnClaim> Page(JsonElement root, int pageNumber, DateTimeOffset now, int? pageSize = null)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data))
            throw new JsonException("Pazarama refund response has no data.");
        var claims = new List<RemoteReturnClaim>();
        var issues = new List<AdapterPageIssue>();
        // A null data or an object without refundList is an empty answer; anything else is not this contract.
        if (data.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null)) throw new JsonException("Pazarama refund response data is not an object.");
        JsonElement rows = default;
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("refundList", out var list))
            rows = list.ValueKind == JsonValueKind.Array ? list : throw new JsonException("Pazarama refundList is not a list.");
        if (rows.ValueKind == JsonValueKind.Array)
            foreach (var row in rows.EnumerateArray())
            {
                var claim = Claim(row, now);
                if (claim is null) issues.Add(new(MarketplaceHub.Application.ReturnQuarantinePolicy.ClaimWithoutOrder, Text(row, "refundId") ?? Text(row, "refundNumber") ?? "unknown", "Pazarama iadesi atlandı: iade veya sipariş numarası yok."));
                else claims.Add(claim);
            }
        var paging = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("responsePage", out var responsePage) && responsePage.ValueKind == JsonValueKind.Object ? responsePage : default;
        var pageIndex = Number(paging, "pageIndex") ?? pageNumber;
        var received = claims.Count + issues.Count;
        var hasMore = received > 0 && (Number(paging, "totalPages") is { } totalPages
            ? pageIndex < totalPages
            : pageSize is > 0 && received >= pageSize);
        return new(claims, hasMore ? (pageIndex + 1).ToString(CultureInfo.InvariantCulture) : null, hasMore, Number(paging, "totalCount") is { } total ? (int)Math.Min(total, int.MaxValue) : null, issues);
    }

    public static RemoteReturnClaim? Claim(JsonElement row, DateTimeOffset now)
    {
        var refundId = Text(row, "refundId") ?? Text(row, "refundNumber");
        var orderNumber = Text(row, "orderNumber");
        if (refundId is null || orderNumber is null) return null;
        var status = CanonicalStatus((int?)Number(row, "refundStatus"));
        var requested = Instant(Text(row, "refundDate"));
        var orderedAt = Instant(Text(row, "orderDate"));
        // The refund names the product by barcode (productCode) and stock code (productStockCode; the field table spells
        // it ProductStockCode). The quantity is read when the answer carries it (the SplitItems note speaks of a
        // "quantity"; the field table has none); otherwise it stays 0 (unknown) and the processor works it out from the
        // refund amount and the order line (ResolveQuantity) or records "adet bilinmiyor" (report item 10).
        var quantity = Decimal(row, "quantity") is > 0 and var read ? read : 0m;
        return new RemoteReturnClaim(
            refundId,
            orderNumber,
            status,
            Text(row, "refundType"),
            Text(row, "description") ?? Text(row, "boDescription"),
            null,
            requested,
            [new RemoteReturnLine(refundId, "", quantity, RawStatus: status, ProductCode: Text(row, "productCode") ?? Text(row, "ProductCode"), StockCode: Text(row, "productStockCode") ?? Text(row, "ProductStockCode"))],
            row.GetRawText(),
            Text(row, "shipmentCompanyName"),
            Text(row, "shipmentCode"),
            null,
            orderedAt,
            RequestedAt: requested);
    }

    // Refund states (getRefund / updateRefund), named as the shared return status canonicalizer understands them.
    // 1 waits for the seller; 2 and 8 are approvals, 4 an approval by Pazarama staff, 6 the automatic approval of
    // a request the seller left alone; 3 and 5 are rejections; 7 is a request the customer withdrew.
    public static string CanonicalStatus(int? status) => status switch
    {
        1 => "WaitingInAction",
        2 or 4 or 6 or 8 => "Accepted",
        3 or 5 => "Rejected",
        7 => "Cancelled",
        // An undocumented code is unknown, not "waiting for the seller": no Onayla/Reddet, an issue is recorded.
        null => "Unknown",
        var other => $"Unknown_{other}"
    };

    // One line per refund row for the log: its number, every field name it carries, and the values of the fields that
    // could tell the return's progress (status, date, cargo, shipment, delivery, tracking). Customer fields and free
    // text are never written; the return cargo code shows only as present. Empty when the page has no rows.
    public static string RowShapes(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("refundList", out var rows) || rows.ValueKind != JsonValueKind.Array)
            return string.Empty;
        var lines = new List<string>();
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) continue;
            var names = row.EnumerateObject().Select(property => property.Name).ToList();
            var facts = row.EnumerateObject()
                .Where(property => ProgressField(property.Name))
                .Select(property => property.Name.Equals("shipmentCode", StringComparison.OrdinalIgnoreCase)
                    ? $"{property.Name}={(property.Value.ValueKind is JsonValueKind.Null || (property.Value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(property.Value.GetString())) ? "none" : "set")}"
                    : $"{property.Name}={ShortValue(property.Value)}");
            lines.Add($"#{Text(row, "refundNumber") ?? "?"} [{string.Join(",", names)}] {string.Join(" ", facts)}");
        }
        return string.Join(" | ", lines);
    }

    private static bool ProgressField(string name)
    {
        var key = name.ToLowerInvariant();
        if (key.StartsWith("customer", StringComparison.Ordinal) || key.Contains("description", StringComparison.Ordinal) || key.Contains("address", StringComparison.Ordinal)) return false;
        return key.Contains("status", StringComparison.Ordinal) || key.Contains("date", StringComparison.Ordinal) || key.Contains("cargo", StringComparison.Ordinal)
            || key.Contains("shipment", StringComparison.Ordinal) || key.Contains("deliver", StringComparison.Ordinal) || key.Contains("track", StringComparison.Ordinal)
            || key.Contains("receiv", StringComparison.Ordinal) || key.Contains("arriv", StringComparison.Ordinal);
    }

    private static string ShortValue(JsonElement value)
    {
        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Null => "null",
            JsonValueKind.Object or JsonValueKind.Array => $"{{{string.Join(",", value.ValueKind == JsonValueKind.Object ? value.EnumerateObject().Select(x => x.Name) : ["list"])}}}",
            _ => value.GetRawText()
        };
        return text.Length > 60 ? text[..60] : text;
    }

    // The refund amount (refundAmount.value, or a plain number), null when it is missing.
    public static decimal? RefundAmount(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("refundAmount", out var amount)) return null;
        if (amount.ValueKind == JsonValueKind.Object) return Decimal(amount, "value");
        return amount.ValueKind == JsonValueKind.Number && amount.TryGetDecimal(out var plain) ? plain : null;
    }

    // How many units the refund covers: the quantity Pazarama sent; else 1 for an order line of one unit (nothing else
    // can come back); else the refund amount over the line's unit price when that is a whole number of units no larger
    // than the line. Null when none of these tells it: the line is then not stored and "adet bilinmiyor" is recorded.
    public static decimal? ResolveQuantity(decimal sentQuantity, decimal? refundAmount, decimal unitPrice, decimal orderLineQuantity)
    {
        if (sentQuantity > 0) return sentQuantity;
        if (orderLineQuantity == 1) return 1;
        if (refundAmount is not > 0 || unitPrice <= 0) return null;
        var units = refundAmount.Value / unitPrice;
        return units == decimal.Truncate(units) && units >= 1 && (orderLineQuantity <= 0 || units <= orderLineQuantity) ? units : null;
    }

    private static decimal? Decimal(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number)) return number;
        return value.ValueKind == JsonValueKind.String ? TextDecimal(value.GetString()) : null;
    }

    // D13: a number sent as text. Pazarama writes its money with "," as the decimal separator (valueString "1,75 TL",
    // decimalSeparator ",", pazarama-api-son.md ~3270-4140), so text with a comma is read the Turkish way ("1.234,50" is
    // 1234.50); NumberStyles.Number with the invariant culture took the comma for a thousands separator and read
    // "1234,50" as 123450. Text without a comma is the invariant dot decimal JSON uses (RemoteJson). Anything else is
    // unknown (null).
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");
    private const NumberStyles TurkishDecimal = NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite
        | NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowThousands;

    internal static decimal? TextDecimal(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null
        : !text.Contains(',', StringComparison.Ordinal) ? RemoteJson.ParseDecimal(text)
        : decimal.TryParse(text, TurkishDecimal, Turkish, out var parsed) ? parsed : null;

    // "6 Ekim 2021 19:46" (Turkish month names) or an ISO instant; Pazarama's clock is Turkey time.
    public static DateTimeOffset? Instant(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        if (System.Text.RegularExpressions.Regex.IsMatch(text, @"(Z|[+-]\d\d:?\d\d)$") && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var withOffset))
            return withOffset.ToUniversalTime();
        string[] formats = ["d MMMM yyyy HH:mm", "d MMMM yyyy H:mm", "yyyy-MM-dd HH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ss.FFFFFFF", "dd.MM.yyyy HH:mm"];
        foreach (var culture in new[] { CultureInfo.GetCultureInfo("tr-TR"), CultureInfo.InvariantCulture })
            if (DateTime.TryParseExact(text, formats, culture, DateTimeStyles.None, out var local))
                return TurkeyTime.FromLocal(local);
        return null;
    }

    private static string? Text(JsonElement element, string property) => RemoteFields.TextOrNullWord(element, property);

    private static long? Number(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
}
