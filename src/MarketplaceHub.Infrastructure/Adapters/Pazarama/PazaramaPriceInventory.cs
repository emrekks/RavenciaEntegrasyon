using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using MarketplaceHub.Application;
using Microsoft.Extensions.Logging;
using static MarketplaceHub.Infrastructure.Adapters.RemoteFields;

namespace MarketplaceHub.Infrastructure.Adapters.Pazarama;

// Price and stock writes (phase 4). Pazarama takes price and stock as two separate requests, each
// keyed by barcode, at least 10 s apart per seller and at most 3000 products per request. Each
// request answers with a data id (a GUID) and the per-barcode result is read later from
// listing-state/batch-id/{dataId}/lake-projections, where it can take hours to appear.
// The shared port carries one operation id, so the two data ids travel together as
// "p:{priceDataId}:{count}|s:{stockDataId}:{count}".
public sealed partial class PazaramaHttpClient : IInventoryPricePort
{
    internal const string PriceUpdate = "product/updatePrice-v2";
    internal const string StockUpdate = "product/updateStock-v2";
    // The second request waits for the shared 10 s price/stock slot inside the HTTP pipeline, so it
    // gets more time than an ordinary call before it counts as timed out.
    private static readonly TimeSpan SpacedRequestTimeout = TimeSpan.FromSeconds(90);

    internal static string BatchResults(string dataId, int page, int size) =>
        $"listing-state/batch-id/{Uri.EscapeDataString(dataId)}/lake-projections?page={page.ToString(CultureInfo.InvariantCulture)}&pageSize={size.ToString(CultureInfo.InvariantCulture)}";

    public async Task<AdapterResult<RemoteOperationRef>> PushPriceAndInventoryAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken)
    {
        var bodies = PazaramaPriceInventoryRules.Split(payloadJson);
        if (bodies is null)
            return Failure<RemoteOperationRef>(AdapterErrorClass.Validation, "PAZARAMA_PRICE_STOCK_PAYLOAD_INVALID",
                $"Pazarama fiyat-stok içeriği beklenen yapıda değil (en fazla {PazaramaPriceInventoryRules.MaxItemsPerRequest} ürün, barkod ve geçerli değerler).",
                HttpStatusCode.UnprocessableEntity);
        var account = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (account is null) return CredentialMissing<RemoteOperationRef>();
        if (WriteBlocked<RemoteOperationRef>(account, "fiyat-stok") is { } blocked) return blocked;

        // Every request waits its turn, so a split send holds the store's other price and stock sends back: its start, each step and its
        // end are logged with their times.
        var (started, splits) = (timeProvider.GetUtcNow(), 0);
        var result = await PushAsync(
            bodies,
            (path, body, token) => SendAsync(account, HttpMethod.Post, path, token, new StringContent(body, System.Text.Encoding.UTF8, "application/json"), SpacedRequestTimeout),
            timeProvider.GetUtcNow,
            cancellationToken,
            context.IsolatesRefusedLines,
            (list, count, left) =>
            {
                splits++;
                logger.LogInformation("Pazarama toplu istek bölünüyor. ConnectionId: {ConnectionId}, Liste: {List}, Satır: {Count}, Kalan ek istek: {Left}", context.ConnectionId, list, count, left);
            });
        if (splits > 0)
            logger.LogInformation("Pazarama toplu istek bölmesi bitti. ConnectionId: {ConnectionId}, Bölme: {Splits}, Süre: {Seconds} sn", context.ConnectionId, splits, (int)(timeProvider.GetUtcNow() - started).TotalSeconds);
        return result;
    }

    // At most this many extra requests split refused requests in one send ("already held"; with isolateRefusals every refusal). Every request waits for the
    // shared 10 s price/stock slot, so the budget keeps a send within a few minutes; what it does not reach stays not sent
    // and comes back in the next send, without the lines this send recorded.
    internal const int MaxSplitRequests = 24;
    internal const string BatchIdMissingCode = "PAZARAMA_BATCH_ID_MISSING";

    // Stock goes first (an unsent stock change risks overselling) and the two requests stand alone:
    // Pazarama refuses a value it already holds, so a retry must not depend on resending the part that
    // was accepted. A part that was refused, or not sent because the other was accepted and this one
    // failed, is kept in the operation id as "{kind}!:{code}:{count}" so its lines are reported as not
    // sent while the accepted part is recorded.
    internal static async Task<AdapterResult<RemoteOperationRef>> PushAsync(
        PazaramaPriceInventoryRules.SplitBodies bodies,
        Func<string, string, CancellationToken, Task<AdapterResult<JsonDocument>>> send,
        Func<DateTimeOffset> now,
        CancellationToken cancellationToken,
        bool isolateRefusals = false,
        Action<string, int, int>? onSplit = null)
    {
        // isolateRefusals (a gathered send): a request refused for any of its values is split like an "already held" one, until the refused
        // barcode stands alone: only that one is refused, any other part that did not go is named not sent (NotSentCode). The barcodes that
        // ended alone and refused in the stock list start alone in the price list, so its other lines need no second search for them.
        var refusedAlone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parts = new List<string>(2);
        RateLimitMetadata? rate = null;
        AdapterError? lastError = null;
        // A held part (a value Pazarama already has) is neither sent nor failed: it does not stop a passing failure of the
        // other part from retrying the whole send, which only meets the same "already held" answer again.
        var accepted = 0;
        var held = 0;
        var splitsLeft = MaxSplitRequests;
        foreach (var (kind, path, items) in new[] { ("s", StockUpdate, bodies.StockItems), ("p", PriceUpdate, bodies.PriceItems) })
        {
            if (items.Count == 0) continue;
            // Pazarama refuses a whole request over one barcode whose value it already holds ("… önceki değerleriyle aynı
            // olamaz") and does not say which one. Such a request is split in halves and each half is sent again, in list
            // order, until the held barcodes stand alone. A part of a split list carries its position in the list
            // ("{kind}:{id}:{count}:{offset}") so the job finds its barcodes.
            var ranges = new Stack<(int Offset, int Count)>(PazaramaPriceInventoryRules.StartRanges(items, refusedAlone, splitsLeft).Reverse());
            var split = ranges.Count > 1;
            splitsLeft -= ranges.Count - 1;
            while (ranges.TryPop(out var range))
            {
                var position = split ? ":" + range.Offset.ToString(CultureInfo.InvariantCulture) : "";
                var count = range.Count.ToString(CultureInfo.InvariantCulture);
                var body = new JsonObject { ["items"] = new JsonArray(items.Skip(range.Offset).Take(range.Count).Select(item => item?.DeepClone()).ToArray()) }.ToJsonString();
                var result = await send(path, body, cancellationToken);
                rate = result.RateLimit ?? rate;
                if (!result.IsSuccess)
                {
                    var alreadyHeld = PazaramaPriceInventoryRules.AlreadyHeld(result.Error!.SafeMessage);
                    if (isolateRefusals && !alreadyHeld && range.Count == 1 && result.Error!.Class == AdapterErrorClass.Validation) refusedAlone.Add(PazaramaPriceInventoryRules.Code(items[range.Offset]));
                    else if (alreadyHeld || isolateRefusals && result.Error!.Class == AdapterErrorClass.Validation)
                    {
                        // One barcode whose value Pazarama already holds: that part is up to date, not failed.
                        if (range.Count == 1)
                        {
                            parts.Add($"{kind}=:{PazaramaBatchMapper.AlreadyHeldMarker}:1{position}");
                            held++;
                            continue;
                        }
                        if (splitsLeft >= 2)
                        {
                            splitsLeft -= 2;
                            split = true;
                            onSplit?.Invoke(kind == "s" ? "stok" : "fiyat", range.Count, splitsLeft);
                            var first = range.Count / 2;
                            ranges.Push((range.Offset + first, range.Count - first));
                            ranges.Push((range.Offset, first));
                            continue;
                        }
                        // The split budget is spent: this range stays not sent (below) and comes back in the next send.
                    }
                    lastError = result.Error!;
                    // Nothing accepted and the failure may be passing: the whole send is retried.
                    if (accepted == 0 && result.Error!.Class is not AdapterErrorClass.Validation) return AdapterResult<RemoteOperationRef>.Failure(result.Error!, result.RateLimit);
                    var refused = !isolateRefusals || range.Count == 1 && result.Error!.Class == AdapterErrorClass.Validation;
                    parts.Add($"{kind}!:{(refused ? PazaramaBatchMapper.MarkerCode(result.Error!.Code) : PazaramaBatchMapper.NotSentCode)}:{count}{position}");
                    continue;
                }
                using var document = result.Value!;
                var dataId = Data(document.RootElement, out var data) && data.ValueKind == JsonValueKind.String ? data.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(dataId))
                {
                    var missing = Failure<RemoteOperationRef>(AdapterErrorClass.ContractViolation, BatchIdMissingCode, "Pazarama fiyat-stok yanıtında işlem numarası (dataId) yok.", HttpStatusCode.BadGateway);
                    if (accepted == 0 && held == 0) return missing;
                    // ADAPTOR-DIGER-3: parts already accepted or held keep their tracking ids; this part, whose result
                    // cannot be read without one, is kept as not sent and comes back in the next send.
                    lastError = missing.Error;
                    parts.Add($"{kind}!:{(isolateRefusals ? PazaramaBatchMapper.NotSentCode : BatchIdMissingCode)}:{count}{position}");
                    continue;
                }
                parts.Add($"{kind}:{dataId}:{count}{position}");
                accepted++;
            }
        }
        // Nothing taken: the request's own refusal, unless its lines were judged apart.
        if (accepted == 0 && held == 0 && lastError is not null && !(isolateRefusals && Math.Max(bodies.StockItems.Count, bodies.PriceItems.Count) > 1)) return AdapterResult<RemoteOperationRef>.Failure(lastError, rate);
        return AdapterResult<RemoteOperationRef>.Success(new(string.Join('|', parts), "PRICE_STOCK_UPDATE", now()), rate);
    }

    public async Task<AdapterResult<RemoteOperationStatus>> GetOperationAsync(AdapterContext context, string externalOperationId, CancellationToken cancellationToken)
    {
        if (externalOperationId.StartsWith("b:", StringComparison.Ordinal) || externalOperationId.StartsWith("c:", StringComparison.Ordinal)
            || externalOperationId.StartsWith("u:", StringComparison.Ordinal) || externalOperationId.StartsWith("i:", StringComparison.Ordinal))
            return await GetProductOperationAsync(context, externalOperationId, cancellationToken);
        var parts = PazaramaBatchMapper.ParseOperation(externalOperationId);
        if (parts.Count == 0)
            return Failure<RemoteOperationStatus>(AdapterErrorClass.Validation, "PAZARAMA_OPERATION_ID_INVALID", "Pazarama işlem numarası geçersiz.", HttpStatusCode.UnprocessableEntity);
        var account = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (account is null) return CredentialMissing<RemoteOperationStatus>();

        var results = new List<(PazaramaBatchMapper.BatchPart Part, IReadOnlyList<PazaramaBatchMapper.BatchItem> Items)>();
        RateLimitMetadata? rate = null;
        foreach (var part in parts)
        {
            var items = new List<PazaramaBatchMapper.BatchItem>();
            if (!part.Sent)
            {
                results.Add((part, items));
                continue;
            }
            for (var page = 1; page <= PazaramaBatchMapper.MaxPages; page++)
            {
                var result = await SendAsync(account, HttpMethod.Get, BatchResults(part.DataId, page, PazaramaBatchMapper.PageSize), cancellationToken);
                rate = result.RateLimit ?? rate;
                if (!result.IsSuccess) return AdapterResult<RemoteOperationStatus>.Failure(result.Error!, result.RateLimit);
                using var document = result.Value!;
                try
                {
                    var read = PazaramaBatchMapper.Page(document.RootElement);
                    var before = items.Count;
                    items.AddRange(read.Items.Where(item => items.All(known => !string.Equals(known.Code, item.Code, StringComparison.OrdinalIgnoreCase))));
                    // Stop when everything announced arrived, or when a page brought nothing new.
                    if (items.Count >= (read.TotalCount ?? 0) || items.Count == before) break;
                }
                catch (JsonException)
                {
                    return Failure<RemoteOperationStatus>(AdapterErrorClass.ContractViolation, "PAZARAMA_BATCH_CONTRACT_INVALID", "Pazarama fiyat-stok sonuç yanıtı beklenen yapıda değil.", HttpStatusCode.BadGateway);
                }
            }
            results.Add((part, items));
        }
        return AdapterResult<RemoteOperationStatus>.Success(PazaramaBatchMapper.Merge(externalOperationId, results), rate);
    }
}

public static class PazaramaPriceInventoryRules
{
    public const int MaxItemsPerRequest = 3000;
    public const int MaxCodeLength = 100;

    // Each list as its request body and as its items in payload order (a refused request is split by position).
    public sealed record SplitBodies(string Price, int PriceCount, string Stock, int StockCount, IReadOnlyList<JsonNode?> PriceItems, IReadOnlyList<JsonNode?> StockItems);

    public static decimal Price(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);

    public static int Quantity(decimal available) => (int)Math.Clamp(decimal.Floor(Math.Max(0, available)), 0, int.MaxValue);

    // The composer writes {"price":[{code,listPrice,salePrice}],"stock":[{code,stockCount}]}; each list
    // becomes the body of its own request. Null when the shape, the counts or a value is not acceptable.
    // Pazarama refuses a request whose price (or stock) equals what it already holds, so a barcode goes into the
    // price list only when its price changed and into the stock list only when its stock changed.
    public static string Payload(IReadOnlyList<(PriceInventoryPushLine Line, bool Price, bool Stock)> lines)
    {
        var price = new JsonArray();
        var stock = new JsonArray();
        foreach (var (line, priceChanged, stockChanged) in lines)
        {
            var sale = Price(line.SalePrice);
            if (priceChanged) price.Add(new JsonObject { ["code"] = line.Barcode, ["listPrice"] = Price(Math.Max(line.ListPrice, sale)), ["salePrice"] = sale });
            if (stockChanged) stock.Add(new JsonObject { ["code"] = line.Barcode, ["stockCount"] = Quantity(line.Quantity) });
        }
        return new JsonObject { ["price"] = price, ["stock"] = stock }.ToJsonString();
    }

    // Pazarama's refusal of a value it already holds: "İndirimli fiyat, liste fiyatı ve stok sayısı önceki değerleriyle aynı olamaz".
    public static bool AlreadyHeld(string? message) =>
        message is not null && message.Contains("önceki değerleriyle aynı olamaz", StringComparison.OrdinalIgnoreCase);

    internal static string Code(JsonNode? item) => ((string?)item?["code"] ?? "").Trim();

    // The parts a list is first sent in: whole, or with each barcode of alone by itself and what lies between them, in list order. Whole
    // when those parts would cost more than the extra requests left.
    internal static IReadOnlyList<(int Offset, int Count)> StartRanges(IReadOnlyList<JsonNode?> items, IReadOnlySet<string> alone, int extraRequestsLeft)
    {
        var ranges = new List<(int Offset, int Count)>();
        var start = 0;
        for (var index = 0; index < items.Count && alone.Count > 0; index++)
        {
            if (!alone.Contains(Code(items[index]))) continue;
            if (index > start) ranges.Add((start, index - start));
            ranges.Add((index, 1));
            start = index + 1;
        }
        if (start < items.Count) ranges.Add((start, items.Count - start));
        return ranges.Count - 1 <= extraRequestsLeft ? ranges : [(0, items.Count)];
    }

    // The hash that marks a price as sent; the composer and the catalog mapping must agree on it.
    // Invariant culture: the mark must not depend on the machine's decimal separator (the live server runs invariant).
    public static string PriceHash(decimal listPrice, decimal salePrice, long priceVersion) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{listPrice:0.00}|{salePrice:0.00}|TRY|{priceVersion}"))));

    public static SplitBodies? Split(string payloadJson)
    {
        try
        {
            if (JsonNode.Parse(payloadJson) is not JsonObject root) return null;
            var price = root["price"] as JsonArray ?? [];
            var stock = root["stock"] as JsonArray ?? [];
            if (price.Count == 0 && stock.Count == 0 || price.Count > MaxItemsPerRequest || stock.Count > MaxItemsPerRequest) return null;
            if (!price.All(PriceItemValid) || !stock.All(StockItemValid)) return null;
            return new(new JsonObject { ["items"] = price.DeepClone() }.ToJsonString(), price.Count, new JsonObject { ["items"] = stock.DeepClone() }.ToJsonString(), stock.Count, price.ToList(), stock.ToList());
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException) { return null; }
    }

    private static bool CodeValid(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var code) && !string.IsNullOrWhiteSpace(code) && code.Trim().Length <= MaxCodeLength;

    private static bool PriceItemValid(JsonNode? node) =>
        node is JsonObject item && CodeValid(item["code"])
        && item["salePrice"] is JsonValue sale && sale.TryGetValue<decimal>(out var salePrice) && salePrice > 0
        && item["listPrice"] is JsonValue list && list.TryGetValue<decimal>(out var listPrice) && listPrice >= salePrice;

    private static bool StockItemValid(JsonNode? node) =>
        node is JsonObject item && CodeValid(item["code"]) && item["stockCount"] is JsonValue count && count.TryGetValue<int>(out var quantity) && quantity >= 0;
}

public static class PazaramaBatchMapper
{
    private static readonly CultureInfo Turkish = new("tr-TR");
    public const int PageSize = 1000;
    public const int MaxPages = 10;

    // Kind "p" or "s" for a sent batch (DataId is Pazarama's id); "p!" or "s!" for a part that was not
    // accepted (DataId is the error code); "p=" or "s=" for a value Pazarama already held (nothing to read back).
    // Offset is the part's first position in its list when the list was split; without it the part is the whole list.
    public sealed record BatchPart(string Kind, string DataId, int ExpectedCount, int? Offset = null)
    {
        public bool Sent => !Kind.EndsWith('!') && !Held;
        public bool Held => Kind.EndsWith('=');
        public string Family => Kind.TrimEnd('!', '=');
    }

    public const string AlreadyHeldMarker = "PAZARAMA_VALUE_ALREADY_HELD";

    // An error code kept inside an operation id: letters, digits and underscores only.
    // The marker of a part that did not go for another reason than its own barcode, in a send that isolates refusals.
    public const string NotSentCode = "PRICE_INVENTORY_NOT_SENT";

    public static string MarkerCode(string? code)
    {
        var safe = new string((code ?? "").Where(character => char.IsAsciiLetterOrDigit(character) || character == '_').Take(64).ToArray());
        return safe.Length == 0 ? "PAZARAMA_REQUEST_REJECTED" : safe;
    }

    public sealed record BatchItem(string Code, BatchState State, string? Detail);

    public sealed record BatchPage(IReadOnlyList<BatchItem> Items, int? TotalCount);

    // C39: PendingApproval is status 5 "Onaya gönderildi": the value was taken but waits for Pazarama staff
    // (a price change past the discount limit); it is not reported as a plain success any more.
    public enum BatchState { Processing, Succeeded, Failed, PendingApproval }

    public const string PendingApprovalStatus = "PENDING_APPROVAL";

    // "p:{id}:{count}|s:{id}:{count}", a part of a split list with ":{offset}" after its count; anything else is not an
    // operation this adapter created.
    public static IReadOnlyList<BatchPart> ParseOperation(string? operationId)
    {
        var parts = new List<BatchPart>();
        foreach (var raw in (operationId ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = raw.Split(':');
            if (fields.Length is not (3 or 4) || fields[0] is not ("p" or "s" or "p!" or "s!" or "p=" or "s=") || fields[1].Length == 0
                || !int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count <= 0) return [];
            int? offset = null;
            if (fields.Length == 4)
            {
                if (!int.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var start)) return [];
                offset = start;
            }
            parts.Add(new(fields[0], fields[1], count, offset));
        }
        return parts;
    }

    // The part of the operation that carried each barcode of one list ("p" or "s"), by the barcode's position in that list.
    public static IReadOnlyDictionary<string, BatchPart> PartsByCode(IReadOnlyList<BatchPart> parts, string family, IReadOnlyList<string> codes)
    {
        var byCode = new Dictionary<string, BatchPart>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in parts.Where(part => part.Family == family))
        {
            var start = part.Offset ?? 0;
            var end = part.Offset is null ? codes.Count : Math.Min(codes.Count, start + part.ExpectedCount);
            for (var index = start; index < end; index++) byCode.TryAdd(codes[index], part);
        }
        return byCode;
    }

    // data.data is the list, data.totalCount the number of results Pazarama has for the batch so far.
    public static BatchPage Page(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            throw new JsonException("Pazarama batch result has no data object.");
        if (!data.TryGetProperty("data", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw new JsonException("Pazarama batch result has no item list.");
        var items = new List<BatchItem>();
        foreach (var row in rows.EnumerateArray())
        {
            var code = Text(row, "code");
            if (code is null) continue;
            items.Add(new(code, State(row), Detail(row)));
        }
        return new(items, data.TryGetProperty("totalCount", out var total) && total.ValueKind == JsonValueKind.Number && total.TryGetInt32(out var count) ? count : null);
    }

    // One barcode's outcome. Price and stock carry their own status (0 done, 1 not completed, 2 error,
    // 3 processing, 5 sent to approval - a price change past the discount limit waits for Pazarama
    // staff, the value itself was accepted). Without those, the overall status text decides.
    internal static BatchState State(JsonElement row)
    {
        var statuses = new List<int>();
        foreach (var section in new[] { "price", "stock" })
            if (row.TryGetProperty(section, out var part) && part.ValueKind == JsonValueKind.Object && part.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Number && status.TryGetInt32(out var value))
                statuses.Add(value);
        // D9: Pazarama's documented answer gives a price sent to approval section status 0 ("Ürün fiyat onayına
        // gönderildi") with the row text "Onaya gönderildi" (pazarama-api-son.md ~905-935): the text or the detail saying
        // so makes it pending approval, not done.
        if (statuses.Count > 0)
            return statuses.Any(x => x == 3) ? BatchState.Processing
                : statuses.All(x => x is 0 or 5) ? (statuses.Any(x => x == 5) || SentToApproval(row) ? BatchState.PendingApproval : BatchState.Succeeded)
                : BatchState.Failed;
        return (Text(row, "operationStatusText") ?? "").ToLower(Turkish) switch
        {
            "başarılı" => BatchState.Succeeded,
            "onaya gönderildi" => BatchState.PendingApproval,
            "işleniyor" => BatchState.Processing,
            "hata oluştu" or "tamamlanamadı" => BatchState.Failed,
            // D10: no result and no text (or one the docs do not list) is no outcome yet: the result is read again
            // (the operation stays IN_PROGRESS), never taken as a refusal.
            _ => BatchState.Processing
        };
    }

    private static bool SentToApproval(JsonElement row)
    {
        if (string.Equals((Text(row, "operationStatusText") ?? "").Trim().ToLower(Turkish), "onaya gönderildi", StringComparison.Ordinal)) return true;
        foreach (var section in new[] { "price", "stock" })
            if (row.TryGetProperty(section, out var part) && part.ValueKind == JsonValueKind.Object
                && (Text(part, "operationDetail") ?? "").ToLower(Turkish).Contains("onayına gönderildi", StringComparison.Ordinal)) return true;
        return false;
    }

    private static string? Detail(JsonElement row)
    {
        foreach (var section in new[] { "price", "stock" })
            if (row.TryGetProperty(section, out var part) && part.ValueKind == JsonValueKind.Object && Text(part, "operationDetail") is { } detail) return detail.Length <= 300 ? detail : detail[..300];
        return Text(row, "operationStatusText");
    }

    // Everything announced must have arrived and nothing may still be processing; only then is the
    // operation complete. A barcode succeeds when its price and its stock result both did.
    public const string PriceRejected = "PAZARAMA_PRICE_REJECTED";
    public const string StockRejected = "PAZARAMA_STOCK_REJECTED";
    public const string PriceAndStockRejected = "PAZARAMA_PRICE_STOCK_REJECTED";

    // One line per barcode; the error code says which of its price and stock Pazarama refused.
    public static RemoteOperationStatus Merge(string operationId, IReadOnlyList<(BatchPart Part, IReadOnlyList<BatchItem> Items)> results)
    {
        foreach (var (part, items) in results)
            if (part.Sent && (items.Count < part.ExpectedCount || items.Any(item => item.State == BatchState.Processing)))
                return new(operationId, "IN_PROGRESS", []);

        var codes = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var priceFailed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stockFailed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pendingApproval = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (part, items) in results)
            foreach (var item in items)
            {
                // A barcode's value refused in the batch result because Pazarama already holds it ("… önceki değerleriyle aynı
                // olamaz") is up to date, as the same refusal of a whole request is (PushAsync): not a failure (O2, scan of
                // 23 Nov 2026: one such line sent the batch to manual review).
                var failed = item.State == BatchState.Failed && !PazaramaPriceInventoryRules.AlreadyHeld(item.Detail);
                if (item.State == BatchState.PendingApproval) pendingApproval.Add(item.Code);
                if (!codes.TryGetValue(item.Code, out var detail) || failed) codes[item.Code] = failed || detail is null ? item.Detail : detail;
                if (failed) (part.Family == "p" ? priceFailed : stockFailed).Add(item.Code);
            }
        var lines = codes.Select(entry =>
        {
            var price = priceFailed.Contains(entry.Key);
            var stock = stockFailed.Contains(entry.Key);
            var code = price && stock ? PriceAndStockRejected : price ? PriceRejected : stock ? StockRejected : null;
            // A pending-approval line was accepted (it is not resent) and says so in its status.
            var status = code is null && pendingApproval.Contains(entry.Key) ? PendingApprovalStatus : entry.Value;
            return new RemoteOperationLine(entry.Key, code is null, null, code, false, status);
        }).ToList();
        return new(operationId, "COMPLETED", lines);
    }

    // How one barcode's price and stock came out. Accepted or held counts as sent; a value Pazarama refused, or a part that
    // was not sent, does not (NotSentCode is that part's error code). MissingResult: a part that was sent has no result line
    // for the barcode.
    public sealed record LineOutcome(bool PriceOk, bool StockOk, string? NotSentCode, bool MissingResult);

    public static Func<string, RemoteOperationLine?, LineOutcome> LineOutcomes(string operationId, string payloadJson)
    {
        var parts = ParseOperation(operationId);
        var (priceList, stockList) = PayloadCodeLists(payloadJson);
        var priceParts = PartsByCode(parts, "p", priceList);
        var stockParts = PartsByCode(parts, "s", stockList);
        var priceCodes = priceList.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stockCodes = stockList.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (barcode, remote) =>
        {
            var pricePart = priceCodes.Contains(barcode) ? priceParts.GetValueOrDefault(barcode) ?? new BatchPart("p!", "PRICE_INVENTORY_LINE_REJECTED", 1) : null;
            var stockPart = stockCodes.Contains(barcode) ? stockParts.GetValueOrDefault(barcode) ?? new BatchPart("s!", "PRICE_INVENTORY_LINE_REJECTED", 1) : null;
            var code = remote?.ErrorCode;
            var priceOk = pricePart is null || pricePart.Held || pricePart.Sent && code is not (PriceRejected or PriceAndStockRejected);
            var stockOk = stockPart is null || stockPart.Held || stockPart.Sent && code is not (StockRejected or PriceAndStockRejected);
            // A part that merely did not go comes first: the line still owes it, whatever became of the other one.
            var notSent = pricePart is { Sent: false, Held: false, DataId: NotSentCode } || stockPart is { Sent: false, Held: false, DataId: NotSentCode } ? NotSentCode
                : !priceOk && pricePart is { Sent: false, Held: false } ? pricePart.DataId : !stockOk && stockPart is { Sent: false, Held: false } ? stockPart.DataId : null;
            return new(priceOk, stockOk, notSent, remote is null && (pricePart?.Sent == true || stockPart?.Sent == true));
        };
    }

    // The barcodes in the price list and in the stock list of a composed payload.
    public static (HashSet<string> Price, HashSet<string> Stock) PayloadCodes(string payloadJson)
    {
        var (price, stock) = PayloadCodeLists(payloadJson);
        return (price.Where(code => code.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase), stock.Where(code => code.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    // The same barcodes in list order, at the positions the requests (and a split request's offsets) used.
    public static (IReadOnlyList<string> Price, IReadOnlyList<string> Stock) PayloadCodeLists(string payloadJson)
    {
        var price = new List<string>();
        var stock = new List<string>();
        try
        {
            if (JsonNode.Parse(payloadJson) is JsonObject root)
            {
                foreach (var (name, list) in new[] { ("price", price), ("stock", stock) })
                    if (root[name] is JsonArray items)
                        foreach (var item in items)
                            list.Add(item?["code"] is JsonValue value && value.TryGetValue<string>(out var code) && !string.IsNullOrWhiteSpace(code) ? code.Trim() : "");
            }
        }
        catch (JsonException) { }
        return (price, stock);
    }
}
