using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using MarketplaceHub.Application;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Adapters.Hepsiburada;

public sealed partial class HepsiburadaHttpClient
{
    // The panel's own cap per inventory-upload. Hepsiburada documents at most 4,000 SKUs in one request (marketplace-docs
    // hepsiburada.md, "Inventory upload without an upload id"); the panel stays below it.
    internal const int MaxInventoryUploadItems = 1000;
    public async Task<AdapterResult<RemoteOperationRef>> PushPriceAndInventoryAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken)
    {
        if (!string.Equals(settings.AuthenticationMode, "BASIC", StringComparison.OrdinalIgnoreCase))
            return await Unsupported<RemoteOperationRef>("Hepsiburada auth biçimi SIT hesabında doğrulanana kadar fiyat/stok yüklemesi gönderilmedi.");
        var account = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (account is null) return Failure<RemoteOperationRef>(AdapterErrorClass.Authentication, "HEPSIBURADA_CREDENTIAL_INVALID", "Hepsiburada bağlantı bilgileri bulunamadı.", HttpStatusCode.Unauthorized);
        if (!ExternalWriteGate.AllowsRuntimeWrite(account.Connection, context, GlobalWritesEnabled)
            || !await authentication.HasVerifiedWriteEvidenceAsync(account.Connection, cancellationToken, MarketplaceCapabilities.PriceWrite, MarketplaceCapabilities.InventoryWrite))
            return await Unsupported<RemoteOperationRef>("Hepsiburada fiyat/stok yüklemesi yalnız dış yazma kapıları ve mağaza/ortam kapsamlı PRICE_WRITE/INVENTORY_WRITE SIT kanıtları sağlandığında kullanılabilir.");
        if (!ValidPriceInventoryPayload(payloadJson, account.Connection.ExternalStoreId))
            return Failure<RemoteOperationRef>(AdapterErrorClass.Validation, "HEPSIBURADA_PRICE_INVENTORY_PAYLOAD_INVALID",
                "Hepsiburada fiyat/stok yüklemesi merchantId, hbSku, merchantSku, fiyat ve adet sözleşmesini sağlamıyor.", HttpStatusCode.BadRequest);
        payloadJson = WithHepsiburadaSkus(payloadJson, await StageHepsiburadaSkusAsync(account, cancellationToken));
        if (!ValidPriceInventoryPayload(payloadJson, account.Connection.ExternalStoreId))
            return Failure<RemoteOperationRef>(AdapterErrorClass.Validation, "HEPSIBURADA_PRICE_INVENTORY_PAYLOAD_INVALID", "Hepsiburada listing hbSku eşlemesi fiyat/stok yüklemesinde yinelenen hbSku üretti.", HttpStatusCode.BadRequest);
        return await UploadInventoryAsync(account, payloadJson, cancellationToken);
    }

    // The upload itself, for a payload the gates and the contract check already passed.
    internal async Task<AdapterResult<RemoteOperationRef>> UploadInventoryAsync(HepsiburadaRequestContext account, string payloadJson, CancellationToken cancellationToken)
    {
        // The listing upload (inventory-uploads) needs a Price on every listing: live 2 Dec 2026 a stock-only full
        // reconciliation batch (500 lines, no price, by the owner's "fiyat değiştirilmez" rule) was refused whole with
        // "The element 'listing' has incomplete content. List of possible elements expected: 'Price'". The documented
        // stock-only upload (stock-uploads: hepsiburadaSku, merchantSku, availableStock; read back by its id) carries a
        // request without prices instead, so no price is sent or changed. A request mixing both is split: the priced lines
        // to the listing upload, the others to the stock upload, each tracked by its own id (LISTING_SPLIT:{listing}|{stock}).
        var kind = InventoryRequestKind(payloadJson);
        if (kind == InventoryRequest.Mixed) return await UploadSplitAsync(account, payloadJson, cancellationToken);
        return await UploadOneAsync(account, payloadJson, kind == InventoryRequest.StockOnly, cancellationToken);
    }

    // A mixed request in two uploads. Both taken: one operation naming both ids. The listing half refused or unclear, or the
    // stock half unclear: the request reads as that half's outcome, and a retry sends both halves again. Sending the taken
    // half again is harmless: its stock and price are absolute values (the same price that half already carried), so
    // nothing is applied twice. The stock half refused for good after the listing half was taken (FS-3, scan of 2 Dec 2026):
    // the listing upload is kept and the stock half is named failed ({FailedHalfPrefix}{code}), so the poll records the
    // listing lines by their own answer and only the stock half's lines as not sent.
    private async Task<AdapterResult<RemoteOperationRef>> UploadSplitAsync(HepsiburadaRequestContext account, string payloadJson, CancellationToken cancellationToken)
    {
        var (priced, stockOnly) = SplitByPrice(payloadJson);
        var listing = await UploadOneAsync(account, priced, stockOnly: false, cancellationToken);
        if (!listing.IsSuccess) return listing;
        var stock = await UploadOneAsync(account, stockOnly, stockOnly: true, cancellationToken);
        if (!stock.IsSuccess && !StockHalfRefusedForGood(stock.Error!)) return stock;
        var stockId = stock.IsSuccess ? stock.Value!.ExternalOperationId : $"{FailedHalfPrefix}{stock.Error!.Code}";
        return AdapterResult<RemoteOperationRef>.Success(new($"{SplitUploadPrefix}{listing.Value!.ExternalOperationId}|{stockId}", "LISTING_SPLIT_UPLOAD", timeProvider.GetUtcNow()), stock.RateLimit ?? listing.RateLimit);
    }

    // A refusal of the stock half that a retry would not change. A quota answer, the panel's own open circuit, refused
    // credentials or an unclear answer fail the request instead, so both halves go again together (review of FS-3).
    internal static bool StockHalfRefusedForGood(AdapterError error) =>
        error.Class is AdapterErrorClass.Validation or AdapterErrorClass.BusinessConflict or AdapterErrorClass.NotFound or AdapterErrorClass.NotSupported;

    internal const string SplitUploadPrefix = "LISTING_SPLIT:";
    // The half of a split request Hepsiburada refused at its send: there is no upload to read, its lines were not taken.
    internal const string FailedHalfPrefix = "LISTING_STOCK_REFUSED:";

    // A split request is read from both uploads, each line's result from its own half. It is finished only when both are:
    // either half still running keeps it waiting. Both refused whole: refused. One half failed: the other half's lines read
    // as usual and the failed half's unnamed lines stay unconfirmed (UnconfirmedPart), so they go again with the next send.
    private async Task<AdapterResult<RemoteOperationStatus>> GetSplitOperationAsync(HepsiburadaRequestContext account, string externalOperationId, CancellationToken cancellationToken)
    {
        var parts = externalOperationId[SplitUploadPrefix.Length..].Split('|');
        static bool PricedHalf(string id) => id.StartsWith("LISTING_INVENTORY:", StringComparison.Ordinal) || id.StartsWith(InventoryVerifiedPrefix, StringComparison.Ordinal);
        static bool StockHalf(string id) => id.StartsWith(StockUploadPrefix, StringComparison.Ordinal) || id.StartsWith(InventoryVerifiedPrefix, StringComparison.Ordinal) || id.StartsWith(FailedHalfPrefix, StringComparison.Ordinal);
        if (parts.Length != 2 || !PricedHalf(parts[0]) || !StockHalf(parts[1]))
            return Failure<RemoteOperationStatus>(AdapterErrorClass.Validation, "HEPSIBURADA_TRACKING_ID_INVALID", "Hepsiburada bölünmüş yükleme numarası geçersiz.", HttpStatusCode.BadRequest);
        var priced = await GetOperationAsync(account, parts[0], cancellationToken);
        if (!priced.IsSuccess) return priced;
        var stock = parts[1].StartsWith(FailedHalfPrefix, StringComparison.Ordinal)
            ? AdapterResult<RemoteOperationStatus>.Success(new(parts[1], "REJECTED", []))
            : await GetOperationAsync(account, parts[1], cancellationToken);
        if (!stock.IsSuccess) return stock;
        var rateLimit = stock.RateLimit ?? priced.RateLimit;
        var (pricedStatus, stockStatus) = (priced.Value!, stock.Value!);
        if (pricedStatus.Status == "IN_PROGRESS" || stockStatus.Status == "IN_PROGRESS")
            return AdapterResult<RemoteOperationStatus>.Success(new(externalOperationId, "IN_PROGRESS", []), rateLimit);
        static bool Failed(RemoteOperationStatus half) => half.Status == "REJECTED" || half.UnlistedLinesUnconfirmed;
        if (pricedStatus.Status == "REJECTED" && stockStatus.Status == "REJECTED")
            return AdapterResult<RemoteOperationStatus>.Success(new(externalOperationId, "REJECTED", []), rateLimit);
        var lines = pricedStatus.Lines.Concat(stockStatus.Lines).ToList();
        var bothFailed = Failed(pricedStatus) && Failed(stockStatus);
        var failedPart = bothFailed ? null : Failed(pricedStatus) ? RemoteOperationParts.Priced : Failed(stockStatus) ? RemoteOperationParts.StockOnly : null;
        return AdapterResult<RemoteOperationStatus>.Success(new(externalOperationId, "COMPLETED", lines, UnlistedLinesUnconfirmed: bothFailed, UnconfirmedPart: failedPart), rateLimit);
    }

    // The priced lines and the price-less lines of a mixed request, each a payload of its own (same merchantId).
    internal static (string Priced, string StockOnly) SplitByPrice(string payloadJson)
    {
        using var document = JsonDocument.Parse(payloadJson);
        var merchantId = document.RootElement.GetProperty("merchantId").GetString();
        var items = document.RootElement.GetProperty("items").EnumerateArray().ToList();
        string Payload(IEnumerable<JsonElement> lines) => JsonSerializer.Serialize(new { merchantId, items = lines.Select(line => JsonSerializer.Deserialize<JsonElement>(line.GetRawText())) });
        return (Payload(items.Where(item => item.TryGetProperty("price", out _))), Payload(items.Where(item => !item.TryGetProperty("price", out _))));
    }

    private async Task<AdapterResult<RemoteOperationRef>> UploadOneAsync(HepsiburadaRequestContext account, string payloadJson, bool stockOnly, CancellationToken cancellationToken)
    {
        using var content = stockOnly
            ? new StringContent(BuildStockUploadJson(payloadJson), Encoding.UTF8, "application/json")
            : new StringContent(BuildInventoryUploadXml(payloadJson), Encoding.UTF8, "application/xml");
        var response = await SendAsync(account, account.ListingBaseAddress, HttpMethod.Post, stockOnly ? StockUpload(account) : InventoryUpload(account), content, cancellationToken);
        using var responseDocument = response.Value;
        var prefix = stockOnly ? StockUploadPrefix : "LISTING_INVENTORY:";
        // A 2xx answer that is not JSON is as unclear as one without an upload id: both are read back below.
        var unreadable2xx = !response.IsSuccess && response.Error is { Code: "HEPSIBURADA_JSON_INVALID", HttpStatus: >= 200 and < 300 };
        if (!response.IsSuccess && !unreadable2xx) return AdapterResult<RemoteOperationRef>.Failure(response.Error!, response.RateLimit);
        var shape = "yanıt JSON değil";
        if (!unreadable2xx)
        {
            try
            {
                var uploadId = HepsiburadaJsonMapper.InventoryUploadId(response.Value!.RootElement);
                return AdapterResult<RemoteOperationRef>.Success(new($"{prefix}{uploadId}", stockOnly ? "LISTING_STOCK_UPLOAD" : "LISTING_INVENTORY_UPLOAD", timeProvider.GetUtcNow()), response.RateLimit);
            }
            catch (JsonException) { shape = InventoryUploadAnswerShape(response.Value!.RootElement); }
            // Live 2 Dec 2026: the full reconciliation's 500-line batch was answered 2xx with {"errors": [...]} and no
            // upload id, ten times. That is Hepsiburada refusing the upload, not an unclear answer: nothing was taken
            // (there is no upload to poll), the job stops with Hepsiburada's own words instead of resending blindly.
            if (InventoryUploadRefusal(response.Value!.RootElement) is { } refusal)
            {
                logger.LogWarning("Hepsiburada stok/fiyat yüklemesini 2xx cevapta errors listesiyle reddetti: {Errors}. ConnectionId: {ConnectionId}", refusal, account.Connection.Id);
                return Failure<RemoteOperationRef>(AdapterErrorClass.Validation, "HEPSIBURADA_INVENTORY_UPLOAD_REFUSED", $"Hepsiburada stok/fiyat yüklemesini reddetti (HTTP 2xx, yükleme numarası yok): {refusal}", HttpStatusCode.BadRequest);
            }
        }
        // Live 2 Dec 2026: a 500-line full reconciliation batch was answered 2xx without an upload id (no refusal, no
        // fault logged), so every attempt read as "outcome unknown" and the same 500 lines were sent blindly again.
        // The outcome is now asked for: the listings of the sent hbSkus are read (documented hbSkuList filter) and
        // compared with the values sent. All applied: done, nothing is sent again. Otherwise it stays unknown (the
        // absolute values go again, which is harmless) and the answer's shape is named.
        logger.LogWarning("Hepsiburada stok/fiyat yüklemesi yükleme numarası vermedi ({Shape}); sonuç listing okumasıyla doğrulanıyor. ConnectionId: {ConnectionId}", shape, account.Connection.Id);
        var differing = await UnconfirmedInventoryLinesAsync(account, payloadJson, cancellationToken);
        if (differing == 0)
            return AdapterResult<RemoteOperationRef>.Success(new($"{InventoryVerifiedPrefix}{timeProvider.GetUtcNow():yyyyMMddHHmmss}", "LISTING_INVENTORY_VERIFIED", timeProvider.GetUtcNow()), response.RateLimit);
        return Failure<RemoteOperationRef>(AdapterErrorClass.ContractViolation, "HEPSIBURADA_INVENTORY_UPLOAD_CONTRACT_INVALID",
            $"Hepsiburada listing yanıtında inventoryUploadId bulunamadı ({shape}); listing okumasında {(differing is { } count ? $"{count} satır gönderilen değerde değil" : "değerler okunamadı")}.", HttpStatusCode.BadGateway);
    }

    internal const string StockUploadPrefix = "LISTING_STOCK:";
    internal static string StockUpload(HepsiburadaRequestContext context) => $"listings/merchantid/{Uri.EscapeDataString(context.Connection.ExternalStoreId)}/stock-uploads";
    internal static string StockUploadStatus(HepsiburadaRequestContext context, string uploadId) => $"listings/merchantid/{Uri.EscapeDataString(context.Connection.ExternalStoreId)}/stock-uploads/id/{Uri.EscapeDataString(uploadId)}";

    internal enum InventoryRequest { WithPrice, StockOnly, Mixed }

    // Every line with a price: the listing upload. No line with a price (a stock-only send): the stock upload. Both: mixed.
    internal static InventoryRequest InventoryRequestKind(string payloadJson)
    {
        using var document = JsonDocument.Parse(payloadJson);
        var items = document.RootElement.GetProperty("items").EnumerateArray().ToList();
        var priced = items.Count(item => item.TryGetProperty("price", out _));
        return priced == items.Count ? InventoryRequest.WithPrice : priced == 0 ? InventoryRequest.StockOnly : InventoryRequest.Mixed;
    }

    // The stock upload body (StockUploadRequestModel, offline doc :6916): hepsiburadaSku, merchantSku, availableStock.
    internal static string BuildStockUploadJson(string payloadJson)
    {
        using var document = JsonDocument.Parse(payloadJson);
        return JsonSerializer.Serialize(document.RootElement.GetProperty("items").EnumerateArray().Select(item => new
        {
            hepsiburadaSku = item.GetProperty("hepsiburadaSku").GetString(),
            merchantSku = item.GetProperty("merchantSku").GetString(),
            availableStock = item.GetProperty("availableStock").GetInt32()
        }));
    }

    // An upload whose answer named no upload id but whose every line the listing read showed at the value sent: there is
    // nothing to poll, its result is complete (Done semantics: no refused line).
    internal const string InventoryVerifiedPrefix = "LISTING_INVENTORY_VERIFIED:";

    // How many sent lines the listing read does not show at the sent value (a line it does not return counts); null when
    // the listings could not be read. Read in pages of hbSkus with the documented hbSkuList filter.
    private async Task<int?> UnconfirmedInventoryLinesAsync(HepsiburadaRequestContext account, string payloadJson, CancellationToken cancellationToken)
    {
        var sent = InventoryLines(payloadJson);
        var seen = new Dictionary<string, (decimal? Stock, decimal? Price)>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in sent.Select(line => line.HbSku).Chunk(InventoryVerifyChunk))
        {
            var query = $"offset=0&limit={InventoryVerifyChunk.ToString(CultureInfo.InvariantCulture)}&hbSkuList={string.Join(',', chunk.Select(Uri.EscapeDataString))}";
            var response = await SendAsync(account, account.ListingBaseAddress, HttpMethod.Get, Listings(account, query), cancellationToken);
            using var document = response.Value;
            if (!response.IsSuccess) return null;
            try
            {
                foreach (var item in HepsiburadaJsonMapper.ListingPage(response.Value!.RootElement).Items)
                {
                    var listing = HepsiburadaJsonMapper.CatalogProduct(item).Variants[0];
                    seen[listing.ExternalVariantId] = (listing.StockQuantity, listing.ListPrice);
                }
            }
            catch (JsonException) { return null; }
        }
        return InventoryLinesNotConfirmed(sent, seen);
    }

    internal const int InventoryVerifyChunk = 50;

    internal sealed record SentInventoryLine(string HbSku, int? Stock, decimal? Price);

    internal static IReadOnlyList<SentInventoryLine> InventoryLines(string payloadJson)
    {
        using var document = JsonDocument.Parse(payloadJson);
        return [.. document.RootElement.GetProperty("items").EnumerateArray().Select(item => new SentInventoryLine(
            item.GetProperty("hepsiburadaSku").GetString()!,
            item.TryGetProperty("availableStock", out var stock) ? stock.GetInt32() : null,
            item.TryGetProperty("price", out var price) ? price.GetDecimal() : null))];
    }

    // A sent line is confirmed when the listing read returns it with the stock (and the price, when one was sent) sent.
    internal static int InventoryLinesNotConfirmed(IReadOnlyList<SentInventoryLine> sent, IReadOnlyDictionary<string, (decimal? Stock, decimal? Price)> seen) =>
        sent.Count(line => !seen.TryGetValue(line.HbSku, out var held)
            || line.Stock is { } stock && held.Stock != stock
            || line.Price is { } price && held.Price != price);

    // The errors a 2xx inventory upload answer lists instead of an upload id ({"errors": [...]}, strings or objects with
    // message/code and the SKU they name), joined; null when it lists none (then the answer stays unclear).
    internal static string? InventoryUploadRefusal(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        var errors = root.EnumerateObject().FirstOrDefault(property => string.Equals(property.Name, "errors", StringComparison.OrdinalIgnoreCase)).Value;
        if (errors.ValueKind != JsonValueKind.Array || errors.GetArrayLength() == 0) return null;
        static string? Field(JsonElement element, params string[] names) => names
            .Select(name => element.EnumerateObject().FirstOrDefault(property => string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)).Value)
            .Where(value => value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
            .Select(value => value.ToString().Trim()).FirstOrDefault(value => value.Length > 0);
        var texts = errors.EnumerateArray().Select(entry => entry.ValueKind switch
        {
            JsonValueKind.String => entry.GetString()?.Trim(),
            JsonValueKind.Object =>
                string.Join(" ",
                    new[] { Field(entry, "merchantSku", "hepsiburadaSku", "hbSku", "sku"), Field(entry, "code", "errorCode"),
                        Field(entry, "message", "description", "error", "reason") }.Where(part => !string.IsNullOrWhiteSpace(part))),
            _ => entry.ToString()
        }).Where(text => !string.IsNullOrWhiteSpace(text)).Select(text => text!).ToList();
        if (texts.Count == 0) return $"{errors.GetArrayLength()} hata kaydı, metin yok";
        var distinct = texts.Distinct(StringComparer.Ordinal).ToList();
        var joined = $"{texts.Count} hata: " + string.Join("; ", distinct.Take(5)) + (distinct.Count > 5 ? $" (+{distinct.Count - 5} farklı hata)" : "");
        return joined.Length <= 600 ? joined : joined[..597] + "…";
    }

    // What a 2xx inventory upload answer without an upload id looks like: its kind and top-level keys (no values).
    internal static string InventoryUploadAnswerShape(JsonElement root) => root.ValueKind switch
    {
        JsonValueKind.Object => "alanlar: " + string.Join(",", root.EnumerateObject().Take(12).Select(property => property.Name.Length > 40 ? property.Name[..40] : property.Name)),
        JsonValueKind.Array => $"dizi, {root.GetArrayLength()} öğe",
        _ => "kök: " + root.ValueKind
    };
    internal static string InventoryUpload(HepsiburadaRequestContext context) => $"listings/merchantid/{Uri.EscapeDataString(context.Connection.ExternalStoreId)}/inventory-uploads";
    internal static string InventoryUploadStatus(HepsiburadaRequestContext context, string uploadId) => $"listings/merchantid/{Uri.EscapeDataString(context.Connection.ExternalStoreId)}/inventory-uploads/id/{Uri.EscapeDataString(uploadId)}";
    internal static string InventoryUploadStatus(string merchantId, string uploadId) => $"listings/merchantid/{Uri.EscapeDataString(merchantId)}/inventory-uploads/id/{Uri.EscapeDataString(uploadId)}";
    internal static bool ValidPriceInventoryPayload(string payloadJson, string merchantId)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("merchantId", out var merchant) || merchant.ValueKind != JsonValueKind.String
                || !string.Equals(merchant.GetString(), merchantId, StringComparison.Ordinal)
                || !root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() < 1 || items.GetArrayLength() > MaxInventoryUploadItems) return false;
            var merchantSkus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hbSkus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) return false;
                var merchantSku = item.TryGetProperty("merchantSku", out var merchantSkuValue) && merchantSkuValue.ValueKind == JsonValueKind.String ? merchantSkuValue.GetString() : null;
                var hbSku = item.TryGetProperty("hepsiburadaSku", out var hbSkuValue) && hbSkuValue.ValueKind == JsonValueKind.String ? hbSkuValue.GetString() : null;
                if (string.IsNullOrWhiteSpace(merchantSku) || merchantSku != merchantSku.Trim() || merchantSku.Any(char.IsWhiteSpace)
                    || string.IsNullOrWhiteSpace(hbSku) || hbSku != hbSku.Trim() || hbSku.Any(char.IsWhiteSpace)
                    || !merchantSkus.Add(merchantSku) || !hbSkus.Add(hbSku)) return false;
                // A listing Hepsiburada fulfils (isFulfilledByHB) goes without a stock: its stock is Hepsiburada's.
                // A stock change alone goes without a price; a line carries at least one of the two.
                var hasStock = item.TryGetProperty("availableStock", out var stockValue);
                if (hasStock && RemoteJson.Int32(stockValue) is not >= 0) return false;
                var hasPrice = item.TryGetProperty("price", out var priceValue);
                if (hasPrice && (RemoteJson.NumberDecimal(priceValue) is not { } price || price <= 0 || decimal.Round(price, 2) != price)) return false;
                if (!hasStock && !hasPrice) return false;
            }
            return true;
        }
        catch (JsonException) { return false; }
    }

    internal static string BuildInventoryUploadXml(string payloadJson)
    {
        using var document = JsonDocument.Parse(payloadJson);
        var items = document.RootElement.GetProperty("items").EnumerateArray().Select(item => new XElement("listing",
            new XElement("HepsiburadaSku", item.GetProperty("hepsiburadaSku").GetString()),
            new XElement("MerchantSku", item.GetProperty("merchantSku").GetString()),
            item.TryGetProperty("price", out var price) ? new XElement("Price", price.GetDecimal().ToString("0.00", CultureInfo.GetCultureInfo("tr-TR"))) : null,
            item.TryGetProperty("availableStock", out var stock) ? new XElement("AvailableStock", stock.GetInt32().ToString(CultureInfo.InvariantCulture)) : null));
        return new XDocument(new XElement("listings", items)).ToString(SaveOptions.DisableFormatting);
    }
}
