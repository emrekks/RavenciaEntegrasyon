using System.Text.RegularExpressions;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

// What came of one line of a price/stock request (PriceStockSendLog.Result).
public static class PriceStockSendResults
{
    // The marketplace took the request; its answer is not read yet.
    public const string Submitted = "SUBMITTED";
    public const string Applied = "APPLIED";
    // Refused as a repeat of values the marketplace already holds (Trendyol 15 minutes, PTT AVM five).
    public const string Unchanged = "UNCHANGED";
    public const string Rejected = "REJECTED";
    // The line or the request failed without a refusal of the line (missing from the answer, upload failed, request refused).
    public const string Failed = "FAILED";
    // A newer price or stock arrived before the answer; the answer was not applied to the newer values.
    public const string Superseded = "SUPERSEDED";
    // The answer never came or could not be read: the marketplace may or may not hold the values.
    public const string Unknown = "UNKNOWN";

    // The code of an UNKNOWN row the repair wrote for a finished job whose answer was not stored: a placeholder, not a poll's
    // answer, so a later poll of the same request (a manual retry) replaces it with the real one.
    public const string UnrecordedCode = "PRICE_INVENTORY_RESULT_UNRECORDED";

    // The code of an APPLIED row PTT AVM answered "no change detected" to although the value differs from the one it was last known to hold,
    // took once more although it showed another price since it last took this one, or called locked (PttAvmUnprovenAnswers): accepted, so it is not sent again for it, but never shown as proven.
    public const string UnprovenNoChange = "PTTAVM_NO_CHANGE_UNPROVEN";

    // What PTT AVM answered to a line it took while a newer price or stock arrived, kept on the SUPERSEDED row: it took the values, or it
    // found no change (which proves none, PttAvmUnprovenAnswers). A SUPERSEDED row without either kept no answer.
    public const string SupersededTaken = "PTTAVM_SUPERSEDED_TAKEN";
    public const string SupersededNoChange = "PTTAVM_SUPERSEDED_NO_CHANGE";

    // How an APPLIED row with UnprovenNoChange is counted, filtered and shown: received, not confirmed. Neither a success nor a problem, and never a stored result.
    public const string Unconfirmed = "UNCONFIRMED";

    public static readonly IReadOnlyList<string> All = [Submitted, Applied, Unchanged, Rejected, Failed, Superseded, Unknown];

    // The results as the panel shows them: the stored ones and Unconfirmed, taken out of Applied.
    public static readonly IReadOnlyList<string> Shown = [.. All, Unconfirmed];
}

// Why a price/stock request was sent (PriceStockSendLog.Trigger).
public static partial class PriceStockSendTriggers
{
    public const string Order = "ORDER";
    public const string ManualStock = "MANUAL_STOCK";
    public const string PriceEdit = "PRICE_EDIT";
    public const string StockImport = "STOCK_IMPORT";
    // Any other stock change (a return restock, a transfer of an unnamed source).
    public const string StockChange = "STOCK_CHANGE";
    public const string Reconcile = "RECONCILE";
    public const string PanelSend = "PANEL_SEND";
    public const string Automatic = "AUTOMATIC";
    // "Stok ve Fiyatı Yeniden Gönder": the owner sent the panel's stock of chosen models again (StockResendPolicy).
    public const string Resend = "RESEND";
    // "Stok ve Fiyat Kontrolü": a full run sent the panel stock of every eligible offer of the connection (FullStockReconcilePolicy).
    public const string FullReconcile = "FULL_RECONCILE";

    public static readonly IReadOnlyList<string> All = [Order, ManualStock, PriceEdit, StockImport, StockChange, Reconcile, PanelSend, Automatic, Resend, FullReconcile];

    // The trigger of an automatic dispatch, read from the source event id the outbox queued it with: "manual:" (a stock
    // edit or transfer), "price:" (a price edit), "catalog-stock:" (stock read from a marketplace catalog) and an order
    // line's "{lineId:N}:{unix ms}..." each name their cause; "superseded:" (a poll's follow-up send of a value an earlier
    // answer may have overwritten, IND-001) is the system's own; anything else is a stock change.
    public static string FromSourceEvent(string? sourceEventId)
    {
        if (string.IsNullOrWhiteSpace(sourceEventId)) return StockChange;
        if (sourceEventId.StartsWith(StockProjectionOutboxPolicy.SupersededSourcePrefix, StringComparison.Ordinal)) return Automatic;
        if (sourceEventId.StartsWith("manual:", StringComparison.Ordinal)) return ManualStock;
        if (sourceEventId.StartsWith("price:", StringComparison.Ordinal)) return PriceEdit;
        if (sourceEventId.StartsWith("catalog-stock:", StringComparison.Ordinal)) return StockImport;
        return OrderLineEvent().IsMatch(sourceEventId) ? Order : StockChange;
    }

    // The trigger a job records: the one its payload names, else what the job itself shows (a job queued before the
    // payload carried one).
    public static string ForJob(string? payloadTrigger, bool manual, bool automatic, bool userTriggered, bool singleVariant)
    {
        if (payloadTrigger is not null && All.Contains(payloadTrigger, StringComparer.Ordinal)) return payloadTrigger;
        if (manual || userTriggered) return PanelSend;
        if (automatic) return singleVariant ? Automatic : Reconcile;
        return PanelSend;
    }

    [GeneratedRegex("^[0-9a-f]{32}:[0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex OrderLineEvent();
}

// The values a marketplace last confirmed for an offer (ChannelOffer.LastSent*), read once per request.
public sealed record PriceStockConfirmedValues(string? Code, decimal? Quantity, decimal? SalePrice, decimal? ListPrice);

public static class PriceStockSendLogPolicy
{
    public const int MaxCodeLength = 100;
    public const int MaxMessageLength = 500;
    public const int MaxBarcodeLength = 256;
    public static readonly TimeSpan Retention = TimeSpan.FromDays(90);

    // One row for a line of a request. The previous values are the ones confirmed for the same code; another code's
    // values say nothing of this one. A field the request left out has no new value.
    public static PriceStockSendLog Row(Guid tenantId, Guid connectionId, string platformCode, Guid jobId, PriceInventoryPushLine line, PriceStockConfirmedValues? confirmed,
        string trigger, string? externalRequestId, DateTimeOffset now, string result = PriceStockSendResults.Submitted, string? errorCode = null, string? errorMessage = null)
    {
        var sameCode = confirmed?.Code is not null && string.Equals(confirmed.Code, line.Barcode, StringComparison.Ordinal);
        var row = new PriceStockSendLog
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            PlatformCode = Cut(platformCode.ToUpperInvariant(), 32)!,
            JobId = jobId,
            VariantId = line.VariantId,
            OfferId = line.OfferId,
            Barcode = Cut(line.Barcode, MaxBarcodeLength) ?? "",
            StockCode = Cut(line.MerchantSku ?? line.HepsiburadaSku ?? line.ExternalVariantId, MaxBarcodeLength),
            PreviousQuantity = sameCode ? confirmed!.Quantity : null,
            PreviousSalePrice = sameCode ? confirmed!.SalePrice : null,
            PreviousListPrice = sameCode ? confirmed!.ListPrice : null,
            NewQuantity = line.QuantityOmitted ? null : line.Quantity,
            NewSalePrice = line.PriceOmitted ? null : line.SalePrice,
            NewListPrice = line.PriceOmitted ? null : line.ListPrice,
            Currency = Cut(string.IsNullOrWhiteSpace(line.Currency) ? "TRY" : line.Currency.Trim().ToUpperInvariant(), 3)!,
            Trigger = trigger,
            ExternalRequestId = RequestKey(externalRequestId),
            Result = PriceStockSendResults.Submitted,
            // Why the line carried no price (PriceInventoryPushLine.PriceNote); an outcome message of its own replaces it.
            ErrorMessage = Cut(line.PriceNote, MaxMessageLength),
            CreatedAt = now.ToUniversalTime()
        };
        if (result != PriceStockSendResults.Submitted) Settle(row, result, errorCode, errorMessage, now);
        return row;
    }

    // The repair's placeholder (UNKNOWN with UnrecordedCode): the one settled row a poll still replaces.
    public static bool IsPlaceholder(PriceStockSendLog row) =>
        row.Result == PriceStockSendResults.Unknown && string.Equals(row.ErrorCode, PriceStockSendResults.UnrecordedCode, StringComparison.Ordinal);

    // The answer for a line. A row already settled keeps its outcome, except the repair's placeholder, which the real
    // answer replaces (its message goes with it: it said the result was not recorded).
    public static void Settle(PriceStockSendLog row, string result, string? errorCode, string? errorMessage, DateTimeOffset now)
    {
        var placeholder = IsPlaceholder(row);
        if (row.Result != PriceStockSendResults.Submitted && !placeholder) return;
        row.Result = result;
        row.ErrorCode = Cut(errorCode, MaxCodeLength);
        row.ErrorMessage = Cut(errorMessage, MaxMessageLength) ?? (placeholder ? null : row.ErrorMessage);
        row.CompletedAt = now.ToUniversalTime();
    }

    public const int MaxRequestKeyLength = 256;

    // The identity a log row keeps of its request. A request id that fits the column is kept as it is. A longer one (Shopify
    // answers a send at once, and its id carries the whole result of every line: three lines already pass 256 characters)
    // keeps its beginning and ends in the SHA-256 of the whole id, so two different ids never share a key and the poll, which
    // looks its rows up by the same key, finds them. Cutting the id off at 256 characters, as before, left the poll looking
    // for an id no row held: the rows stayed "Gönderildi · Yanıt Bekleniyor" for ever while the offers were already recorded.
    public static string? RequestKey(string? externalRequestId)
    {
        if (string.IsNullOrWhiteSpace(externalRequestId)) return null;
        var id = externalRequestId.Trim();
        if (id.Length <= MaxRequestKeyLength) return id;
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id))).ToLowerInvariant();
        return string.Concat(id.AsSpan(0, MaxRequestKeyLength - digest.Length - 1), "#", digest);
    }

    // The key the rows of a request were written with before RequestKey (the id cut off at 256 characters); only the repair
    // reads it, to recognise such a row of its own job.
    public static string? LegacyRequestKey(string? externalRequestId) => Cut(externalRequestId, MaxRequestKeyLength);

    private static string? Cut(string? value, int length)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= length ? trimmed : trimmed[..length];
    }
}

// The log list: newest first (oldest first with OldestFirst), at most Limit rows (default 50, max 100); After is the
// NextCursor of the previous page in the same order. Standing: PRICE_REJECTED, STOCK_REJECTED or PRICE_STOCK_REJECTED for
// only the refusals that still stand, one line per size (what Sorunlar counts).
public sealed record PriceStockSendLogQuery(int? Limit = null, string? After = null, IReadOnlyList<string>? Platforms = null, Guid? ConnectionId = null,
    DateTimeOffset? From = null, DateTimeOffset? To = null, string? Search = null, IReadOnlyList<string>? Results = null, IReadOnlyList<string>? Triggers = null,
    bool OldestFirst = false, IReadOnlyList<Guid>? JobIds = null, string? Standing = null, Guid? VariantId = null)
{
    public const int DefaultLimit = 50;
    public const int MaximumLimit = 100;
    public const int MaximumSearchLength = 100;
    public int EffectiveLimit => Math.Clamp(Limit ?? DefaultLimit, 1, MaximumLimit);
}

public sealed record PriceStockSendLogView(
    Guid Id,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    Guid ConnectionId,
    string PlatformCode,
    string? StoreName,
    Guid JobId,
    Guid VariantId,
    Guid? ProductId,
    string? ProductTitle,
    string? ImageUrl,
    string Barcode,
    string? StockCode,
    string? ModelCode,
    decimal? PreviousQuantity,
    decimal? NewQuantity,
    decimal? PreviousSalePrice,
    decimal? NewSalePrice,
    decimal? PreviousListPrice,
    decimal? NewListPrice,
    string Currency,
    string Trigger,
    string Result,
    string? ErrorCode,
    string? ErrorMessage,
    string? ExternalRequestId,
    // The variant's options as the card holds them now (renk / beden); null when it has none.
    string? OptionText = null);

// One result's row count for the summary above the log.
public sealed record PriceStockSendLogCount(string Result, int Count);

public interface IPriceStockSendLogService
{
    Task<ServiceResult<PageResult<PriceStockSendLogView>>> PageAsync(Guid tenantId, PriceStockSendLogQuery query, CancellationToken cancellationToken);

    // Rows per result under the list's filters except the result filter; Results, After, Limit and OldestFirst are ignored.
    Task<ServiceResult<IReadOnlyList<PriceStockSendLogCount>>> CountsAsync(Guid tenantId, PriceStockSendLogQuery query, CancellationToken cancellationToken);

    // A numbered page in the list's order (newest first, then by id): take rows (1-200) after skip, with every row the
    // filters keep counted; After and Limit are ignored.
    Task<ServiceResult<CountedPage<PriceStockSendLogView>>> OffsetPageAsync(Guid tenantId, PriceStockSendLogQuery query, int skip, int take, CancellationToken cancellationToken);
}
