using System.Globalization;
using System.Net;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Adapters.PttAvm;

// Price and stock writes (phase 4). UpdateProductsStockPrice takes up to 1000 products keyed by barcode with the
// VAT-inclusive price, the VAT rate and the stock (0-9999) in one request, queues it and answers a tracking id;
// GetProductsTrackingResult later answers each barcode's outcome. PTT AVM refuses the same request again within five
// minutes. Every send passes the adapter's write gate, so nothing leaves while external writes are off. Variants of
// a product are keyed by their attributes on PTT AVM's side: a product with variants goes by its barcode (the model
// code) with each variant's colour/size, stock and price difference in Variants.
public sealed partial class PttAvmHttpClient : IInventoryPricePort, IPttAvmProductStockPort
{
    // The check of a stock-only send of some variants (PttAvmPartialVariantPolicy), read fresh: per product its own stock and
    // VAT-inclusive price (StokKontrolListesi by barcode: Miktar "Ürünün stok bilgisini içerir", KDVli) and the records
    // GetProductsWithVariants lists for it with their PriceDifference and Quantity (the variant list is read once for all
    // the products). Live (2 Dec 2026) the records are the model's colour and size values, each with its price difference
    // and Quantity 0.
    public async Task<AdapterResult<IReadOnlyList<PttAvmProductStockResult>>> ReadProductStocksAsync(AdapterContext context, IReadOnlyList<string> productBarcodes, CancellationToken cancellationToken)
    {
        var load = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (load.Account is null) return CredentialFailure<IReadOnlyList<PttAvmProductStockResult>>(load);
        return await ReadProductStocksAsync(load.Account, productBarcodes, cancellationToken);
    }

    internal async Task<AdapterResult<IReadOnlyList<PttAvmProductStockResult>>> ReadProductStocksAsync(PttAvmRequestContext account, IReadOnlyList<string> productBarcodes, CancellationToken cancellationToken)
    {
        var rows = new List<(string Code, XElement? Row, string? ErrorCode)>();
        RateLimitMetadata? rate = null;
        foreach (var code in productBarcodes.Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var list = await SendSoapAsync(account, StockList, StockListParameters(account.Connection.ExternalStoreId, 0, code), cancellationToken);
            rate = list.RateLimit ?? rate;
            if (!list.IsSuccess) { rows.Add((code, null, list.Error!.Code)); continue; }
            var row = ContractItems(list.Value!, "StokKontrolDetay").FirstOrDefault(x => string.Equals(ContractValue(x, "Barkod"), code, StringComparison.OrdinalIgnoreCase));
            rows.Add((code, row, row is null ? PttAvmPartialVariantPolicy.NotListedCode : null));
        }
        if (rows.All(x => x.Row is null)) return AdapterResult<IReadOnlyList<PttAvmProductStockResult>>.Success(rows.Select(x => new PttAvmProductStockResult(x.Code, null, x.ErrorCode)).ToList(), rate);
        var variants = await VariantListAsync(account, refresh: true, cancellationToken);
        if (!variants.IsSuccess) return AdapterResult<IReadOnlyList<PttAvmProductStockResult>>.Failure(variants.Error!, variants.RateLimit ?? rate);
        var results = rows.Select(x => x.Row is null
                ? new PttAvmProductStockResult(x.Code, null, x.ErrorCode)
                : new PttAvmProductStockResult(x.Code, ProductStockRead(x.Code, x.Row, variants.Value!.GetValueOrDefault(x.Code) ?? []), null))
            .ToList();
        return AdapterResult<IReadOnlyList<PttAvmProductStockResult>>.Success(results, variants.RateLimit ?? rate);
    }

    // A record is keyed as the variant links name it: its barcode, else "{product barcode}/{VariantId}". KDVli 0 or missing
    // is no price (the check then cannot judge the product).
    internal static PttAvmProductStockRead ProductStockRead(string code, XElement row, IReadOnlyList<XElement> entries)
    {
        var records = entries
            .SelectMany(PttAvmVariantMapper.Read)
            .Select(read => (Key: read.Barcode ?? (read.VariantId is { } id ? PttAvmVariantMapper.ModelVariantId(code, id) : null), Read: read))
            .Where(x => x.Key is not null)
            .GroupBy(x => x.Key!, StringComparer.OrdinalIgnoreCase)
            .Select(group => new PttAvmVariantRecordRead(group.Key, group.First().Read.Price, group.First().Read.Quantity, RemoteJson.ParseDecimal(ContractValue(group.First().Read.Source, "Limit"))))
            .ToList();
        var rawPrice = RemoteJson.ParseDecimal(ContractValue(row, "KDVli"));
        // Live (SLR005LD, 3 Dec 2026 19:05Z) a product with variants answers KDVli 0 and its price as KDVsiz with KDVOran: those
        // are the price the check compares then (KDVsiz 0 or missing is no price).
        var withoutVat = RemoteJson.ParseDecimal(ContractValue(row, "KDVsiz"));
        return new(RemoteJson.ParseDecimal(ContractValue(row, "Miktar")), PttAvmProductMapper.SalePrice(row, null), records,
            withoutVat > 0 ? withoutVat : null, RemoteJson.ParseDecimal(ContractValue(row, "KDVOran")))
        {
            PriceWithVatState = rawPrice is null ? PttAvmReadValueStates.Missing : rawPrice <= 0 ? PttAvmReadValueStates.Zero : PttAvmReadValueStates.Present,
            RawEntries = entries.Count,
            RowFields = PresenceShape(row),
            RecordFields = entries.Count > 0 ? PresenceShape(entries[0]) : null,
            CombinationNamedRecords = entries.Count(entry => ContractValue(entry, "VariantName")?.Contains('/', StringComparison.Ordinal) == true)
        };
    }

    // 3 Dec 2026 (second diagnosis): live the product row answered KDVli 0 and the variant list fewer records than the panel
    // has variants (17 of 63; the records look like colour and size values, not combinations). Which fields an answer
    // carries and how, never their values: "Name:set|zero|empty|nil|listN" per child element, at most 60.
    internal static string PresenceShape(XElement element) =>
        string.Join(",",
            element.Elements().Take(60)
                .Select(child =>
                    $"{child.Name.LocalName}:{(IsNil(child) ? "nil" : child.HasElements ? $"list{child.Elements().Count()}" : child.Value.Trim().Length == 0 ? "empty" : RemoteJson.ParseDecimal(child.Value.Trim()) == 0 ? "zero" : "set")}"));

    internal const string StockPriceUpdate = "UpdateProductsStockPrice";
    internal const string ProductsTracking = "GetProductsTrackingResult";
    internal const string RequestsNamespace = "http://schemas.datacontract.org/2004/07/ePttAVMService.Model.Requests";
    internal const string TrackingOperationPrefix = "t:";

    public async Task<AdapterResult<RemoteOperationRef>> PushPriceAndInventoryAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken)
    {
        var items = PttAvmPriceInventoryRules.Items(payloadJson);
        if (items is null)
            return Failure<RemoteOperationRef>(AdapterErrorClass.Validation, "PTTAVM_PRICE_STOCK_PAYLOAD_INVALID",
                $"PttAVM fiyat-stok içeriği beklenen yapıda değil (en fazla {PttAvmPriceInventoryRules.MaxItemsPerRequest} ürün, barkod ve geçerli değerler).",
                HttpStatusCode.UnprocessableEntity);
        var load = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (load.Account is null) return CredentialFailure<RemoteOperationRef>(load);
        if (WriteBlocked<RemoteOperationRef>(load.Account, "fiyat-stok") is { } blocked) return blocked;

        var result = await SendSoapAsync(load.Account, StockPriceUpdate, [new("items", PttAvmPriceInventoryRules.ItemsXml(items), Raw: true)], cancellationToken);
        if (!result.IsSuccess) return AdapterResult<RemoteOperationRef>.Failure(result.Error!, result.RateLimit);
        return StockPriceAnswer(result.Value!, timeProvider.GetUtcNow(), result.RateLimit);
    }

    // UpdateProductsStockPrice's answer: a tracking id, or a refusal. "Aynı isteği ancak 5 dakika sonra tekrardan
    // gönderebilirsiniz" is not a refusal of the values: the request did not run and may go again after the window
    // (the job decides whether PTT AVM already holds the values). Any other refusal is final for this payload.
    internal static AdapterResult<RemoteOperationRef> StockPriceAnswer(XElement answer, DateTimeOffset now, RateLimitMetadata? rateLimit)
    {
        var trackingId = ContractValue(answer, "TrackingId");
        if (string.Equals(ContractValue(answer, "Success"), "true", StringComparison.OrdinalIgnoreCase) && trackingId is not null)
            return AdapterResult<RemoteOperationRef>.Success(new(TrackingOperationPrefix + trackingId, "PRICE_STOCK_UPDATE", now), rateLimit);
        var message = ContractValue(answer, "Message");
        if (PttAvmProductPayloadRules.IsRepeatRequestRefusal(message))
            return AdapterResult<RemoteOperationRef>.Failure(PttAvmProductPayloadRules.RepeatRequestError((int)HttpStatusCode.TooManyRequests), new RateLimitMetadata(null, null, PttAvmProductPayloadRules.RepeatRequestWait));
        return AdapterResult<RemoteOperationRef>
            .Failure(new(AdapterErrorClass.Validation, "PTTAVM_PRICE_STOCK_REJECTED",
                $"PttAVM fiyat-stok isteğini kabul etmedi: {message ?? "gerekçe verilmedi"}.", (int)HttpStatusCode.UnprocessableEntity, null, null),
                rateLimit);
    }

    // Serves the tracking ids ("t:{trackingId}"); the id of an opening or closing carries its own answer (PttAvmSaleStatusRules).
    public async Task<AdapterResult<RemoteOperationStatus>> GetOperationAsync(AdapterContext context, string externalOperationId, CancellationToken cancellationToken)
    {
        if (PttAvmSaleStatusRules.Operation(externalOperationId) is { } saleStatus) return AdapterResult<RemoteOperationStatus>.Success(saleStatus);
        if (!externalOperationId.StartsWith(TrackingOperationPrefix, StringComparison.Ordinal) || externalOperationId.Length <= TrackingOperationPrefix.Length)
            return Failure<RemoteOperationStatus>(AdapterErrorClass.Validation, "PTTAVM_OPERATION_ID_INVALID", "PttAVM işlem numarası geçersiz.", HttpStatusCode.UnprocessableEntity);
        var load = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (load.Account is null) return CredentialFailure<RemoteOperationStatus>(load);
        var result = await SendSoapAsync(load.Account, ProductsTracking, [new("trackingId", externalOperationId[TrackingOperationPrefix.Length..])], cancellationToken);
        if (!result.IsSuccess) return AdapterResult<RemoteOperationStatus>.Failure(result.Error!, result.RateLimit);
        return PttAvmPriceInventoryRules.Tracking(externalOperationId, result.Value!) is { } status
            ? AdapterResult<RemoteOperationStatus>.Success(status, result.RateLimit)
            : Failure<RemoteOperationStatus>(AdapterErrorClass.ContractViolation, "PTTAVM_TRACKING_CONTRACT_INVALID", $"PttAVM işlem sonucu beklenen yapıda değil (yanıt öğeleri: {ElementShape(result.Value)}).", HttpStatusCode.BadGateway);
    }
}

public static class PttAvmPriceInventoryRules
{
    public const int MaxItemsPerRequest = 1000;
    public const int MaxQuantity = 9999;
    public const int MaxBarcodeLength = 250;
    // PTT AVM takes these VAT rates only; another rate is left out so PTT AVM keeps the one it holds.
    private static readonly decimal[] VatRates = [0m, 1m, 10m, 20m];

    public const int MaxVariantsPerProduct = 100;

    // A product with variants carries no stock of its own: PTT AVM sets it to the sum of the variants it holds. Each
    // variant is named by its colour and size (Definition "Renk"/"Beden"), and its Price is the VAT-inclusive
    // difference from the product's price. A stock-only send of some variants (PriceWithVat null) carries no price at all,
    // neither the product's nor a variant's: the WSDL leaves both optional (minOccurs 0) and the docs ask for the changed
    // variants and fields only, so PTT AVM keeps the product price and every difference it holds.
    public sealed record Item(string Barcode, decimal? PriceWithVat, decimal? VatRate, int? Quantity, IReadOnlyList<VariantItem>? Variants = null)
    {
        public bool Equals(Item? other) => other is not null && Barcode == other.Barcode && PriceWithVat == other.PriceWithVat && VatRate == other.VatRate && Quantity == other.Quantity
            && (Variants ?? []).SequenceEqual(other.Variants ?? []);
        public override int GetHashCode() => HashCode.Combine(Barcode, PriceWithVat, VatRate, Quantity);
    }

    public sealed record VariantItem(IReadOnlyList<VariantAttribute> Attributes, int Quantity, decimal? Price)
    {
        public bool Equals(VariantItem? other) => other is not null && Quantity == other.Quantity && Price == other.Price && Attributes.SequenceEqual(other.Attributes);
        public override int GetHashCode() => HashCode.Combine(Quantity, Price, Attributes.Count);
    }

    public sealed record VariantAttribute(string Definition, string Value);

    public static decimal Price(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);

    public static int Quantity(decimal available) => (int)Math.Clamp(decimal.Floor(Math.Max(0, available)), 0, MaxQuantity);

    public static decimal? VatRate(decimal? rate) => rate is { } value && VatRates.Contains(value) ? value : null;

    public static string PriceHash(decimal salePrice, decimal? vatRate, long priceVersion) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{salePrice:0.00}|{vatRate?.ToString("0", CultureInfo.InvariantCulture) ?? "-"}|TRY|{priceVersion}"))));

    // One product per linked barcode: {"items":[{barcode, priceWithVat, vatRate?, quantity}]}.
    public static string Payload(IReadOnlyList<(PriceInventoryPushLine Line, decimal? VatRate)> lines) =>
        Payload(lines.Select(x => new Item(x.Line.Barcode, Price(x.Line.SalePrice), VatRate(x.VatRate), Quantity(x.Line.Quantity))).ToList());

    // {"items":[{barcode, priceWithVat, vatRate?, quantity?, variants?:[{attributes:[{definition, value}], quantity, price}]}]}.
    public static string Payload(IReadOnlyList<Item> items)
    {
        var list = new JsonArray();
        foreach (var item in items)
        {
            var entry = new JsonObject { ["barcode"] = item.Barcode };
            if (item.PriceWithVat is { } price) entry["priceWithVat"] = Price(price);
            if (VatRate(item.VatRate) is { } rate) entry["vatRate"] = rate;
            if (item.Quantity is { } quantity) entry["quantity"] = quantity;
            if (item.Variants is { Count: > 0 } variants)
            {
                var variantList = new JsonArray();
                foreach (var variant in variants)
                {
                    var attributes = new JsonArray();
                    foreach (var attribute in variant.Attributes) attributes.Add(new JsonObject { ["definition"] = attribute.Definition, ["value"] = attribute.Value });
                    var variantEntry = new JsonObject { ["attributes"] = attributes, ["quantity"] = variant.Quantity };
                    if (variant.Price is { } difference) variantEntry["price"] = Price(difference);
                    variantList.Add(variantEntry);
                }
                entry["variants"] = variantList;
            }
            list.Add(entry);
        }
        return new JsonObject { ["items"] = list }.ToJsonString();
    }

    // Null when the shape, the count or a value is not acceptable.
    public static IReadOnlyList<Item>? Items(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            if (!document.RootElement.TryGetProperty("items", out var list) || list.ValueKind != JsonValueKind.Array) return null;
            var items = new List<Item>();
            foreach (var entry in list.EnumerateArray())
            {
                var barcode = entry.TryGetProperty("barcode", out var code) && code.ValueKind == JsonValueKind.String ? code.GetString()?.Trim() : null;
                var price = RemoteJson.NumberDecimal(entry, "priceWithVat");
                var quantity = RemoteJson.Int32(entry, "quantity");
                var vat = RemoteJson.NumberDecimal(entry, "vatRate");
                var hasVariants = entry.TryGetProperty("variants", out var variantValue);
                var variants = hasVariants && variantValue.ValueKind == JsonValueKind.Array ? Variants(variantValue) : null;
                // PTT AVM refuses a price of 1 or less; a product without variants carries its stock, one with variants does not.
                // A stock-only send of a product's variants carries no price and no VAT rate anywhere.
                var stockOnly = price is null && variants is not null;
                if (string.IsNullOrEmpty(barcode) || barcode.Length > MaxBarcodeLength || vat is not null && VatRate(vat) is null) return null;
                if (stockOnly ? vat is not null || variants!.Any(x => x.Price is not null) : price is not > 1 || variants is not null && variants.Any(x => x.Price is null)) return null;
                if (hasVariants && variants is null) return null;
                if (variants is null ? quantity is not (>= 0 and <= MaxQuantity) : quantity is not null) return null;
                if (variants is not null && (variants.Sum(x => x.Quantity) > MaxQuantity || !stockOnly && variants.Any(x => price!.Value + x.Price!.Value <= 1))) return null;
                items.Add(new(barcode, price is { } value ? Price(value) : null, vat, quantity, variants));
            }
            return items.Count is > 0 and <= MaxItemsPerRequest && items.Select(x => x.Barcode).Distinct(StringComparer.OrdinalIgnoreCase).Count() == items.Count ? items : null;
        }
        catch (JsonException) { return null; }
    }

    // What PTT AVM tells two variants of a product apart by; a request that names one twice is refused whole (Items).
    internal static string NameKey(IReadOnlyList<VariantAttribute> attributes) => string.Join("|", attributes.Select(a => $"{a.Definition.Trim()}={a.Value.Trim()}".ToUpperInvariant()));

    private static List<VariantItem>? Variants(JsonElement list)
    {
        var variants = new List<VariantItem>();
        foreach (var entry in list.EnumerateArray())
        {
            if (!entry.TryGetProperty("attributes", out var attributeList) || attributeList.ValueKind != JsonValueKind.Array) return null;
            var attributes = new List<VariantAttribute>();
            foreach (var attribute in attributeList.EnumerateArray())
            {
                var definition = attribute.TryGetProperty("definition", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString()?.Trim() : null;
                var value = attribute.TryGetProperty("value", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString()?.Trim() : null;
                if (string.IsNullOrEmpty(definition) || string.IsNullOrEmpty(value) || definition.Length > 100 || value.Length > 100) return null;
                attributes.Add(new(definition, value));
            }
            var quantity = RemoteJson.Int32(entry, "quantity");
            var price = RemoteJson.NumberDecimal(entry, "price");
            // A variant without "price" is a stock-only entry; Items checks that the whole product goes so.
            if (attributes.Count == 0 || quantity is not (>= 0 and <= MaxQuantity) || entry.TryGetProperty("price", out _) && price is null) return null;
            variants.Add(new(attributes, quantity.Value, price is { } difference ? Price(difference) : null));
        }
        var keys = variants.Select(x => NameKey(x.Attributes)).ToList();
        return variants.Count is > 0 and <= MaxVariantsPerProduct && keys.Distinct(StringComparer.Ordinal).Count() == keys.Count ? variants : null;
    }

    // ProductStockPriceRequest fields in the data-contract (alphabetical) order of the service schema:
    // Barcode, PriceWithVAT, Quantity, VATRate, Variants{Variant{Attributes{Attribute{Definition, Value}}, Price, Quantity}}.
    internal static string ItemsXml(IReadOnlyList<Item> items)
    {
        var xml = new StringBuilder();
        foreach (var item in items)
        {
            xml.Append($"""<ept:ProductStockPriceRequest xmlns:ept="{PttAvmHttpClient.RequestsNamespace}">""");
            xml.Append("<ept:Barcode>").Append(SecurityElement.Escape(item.Barcode)).Append("</ept:Barcode>");
            // Left out on a stock-only variant send (minOccurs 0), as is each variant's Price.
            if (item.PriceWithVat is { } price) xml.Append("<ept:PriceWithVAT>").Append(price.ToString("0.00", CultureInfo.InvariantCulture)).Append("</ept:PriceWithVAT>");
            if (item.Quantity is { } quantity) xml.Append("<ept:Quantity>").Append(quantity.ToString(CultureInfo.InvariantCulture)).Append("</ept:Quantity>");
            if (item.VatRate is { } rate) xml.Append("<ept:VATRate>").Append(rate.ToString("0", CultureInfo.InvariantCulture)).Append("</ept:VATRate>");
            if (item.Variants is { Count: > 0 } variants)
            {
                xml.Append("<ept:Variants>");
                foreach (var variant in variants)
                {
                    xml.Append("<ept:Variant><ept:Attributes>");
                    foreach (var attribute in variant.Attributes)
                        xml.Append("<ept:Attribute><ept:Definition>").Append(SecurityElement.Escape(attribute.Definition)).Append("</ept:Definition><ept:Value>").Append(SecurityElement.Escape(attribute.Value)).Append("</ept:Value></ept:Attribute>");
                    xml.Append("</ept:Attributes>");
                    if (variant.Price is { } difference) xml.Append("<ept:Price>").Append(difference.ToString("0.00", CultureInfo.InvariantCulture)).Append("</ept:Price>");
                    xml.Append("<ept:Quantity>").Append(variant.Quantity.ToString(CultureInfo.InvariantCulture)).Append("</ept:Quantity>");
                    xml.Append("</ept:Variant>");
                }
                xml.Append("</ept:Variants>");
            }
            xml.Append("</ept:ProductStockPriceRequest>");
        }
        return xml.ToString();
    }

    // PTT AVM's "Ürün bilgilerinde herhangi bir değişiklik tespit edilemedi.", whatever status comes with it. A succeeded line carries the
    // answer's text as its Status, so the same words name it there (PttAvmNoChangeMeasure).
    internal static bool SaysNoChange(string? text) => text is not null && PttAvmOrderMapper.Fold(text).Contains("degisiklik tespit edilemedi", StringComparison.Ordinal);

    // The warning the document announces for a locked product ("Kilitli ürünler güncellenemezken … bir uyarı mesajı sağlanacaktır"), read from
    // the text of an accepted line. Its exact words and the status it comes with are not documented and not seen yet.
    internal static bool SaysLocked(string? text) => text is not null && PttAvmOrderMapper.Fold(text).Contains("kilit", StringComparison.Ordinal);

    // GetProductsTrackingResultResult {Status, Progress, ProductsSubTrackingResult{ProductBasedInfos{ProductBasedInfo*}}}.
    // Waiting/InProgress anywhere is IN_PROGRESS; otherwise every barcode is final and the operation is COMPLETED,
    // a line succeeding when PTT AVM completed it without a failure reason, or found nothing to change.
    public static RemoteOperationStatus? Tracking(string operationId, XElement result)
    {
        var overall = PttAvmHttpClient.ContractValue(result, "Status");
        if (overall is null) return null;
        var infos = result.Descendants().Where(x => x.Name.LocalName == "ProductBasedInfo").ToList();
        var lines = new List<RemoteOperationLine>();
        var pending = overall.Equals("Waiting", StringComparison.OrdinalIgnoreCase) || overall.Equals("InProgress", StringComparison.OrdinalIgnoreCase);
        foreach (var info in infos)
        {
            var barcode = PttAvmHttpClient.ContractValue(info, "Barcode");
            var status = PttAvmHttpClient.ContractValue(info, "Status") ?? "";
            if (barcode is null) continue;
            if (status.Equals("Waiting", StringComparison.OrdinalIgnoreCase) || status.Equals("InProgress", StringComparison.OrdinalIgnoreCase)) pending = true;
            var message = PttAvmHttpClient.ContractValue(info, "Message");
            var reasons = info.Elements().FirstOrDefault(x => x.Name.LocalName == "FailureReasons")?.Elements().Select(x => x.Value.Trim()).Where(x => x.Length > 0).ToList() ?? [];
            var unchanged = SaysNoChange(message);
            var succeeded = status.Equals("Completed", StringComparison.OrdinalIgnoreCase) && reasons.Count == 0 || unchanged;
            var text = string.Join(" ", new[] { message }.Concat(reasons).Where(x => !string.IsNullOrWhiteSpace(x)));
            lines.Add(new(barcode, succeeded, PttAvmHttpClient.ContractValue(info, "ProductId"),
                succeeded ? null : status.Equals("Completed", StringComparison.OrdinalIgnoreCase) ? "PTTAVM_PRODUCT_UPDATE_PARTIAL" : "PTTAVM_PRODUCT_UPDATE_CANCELLED",
                false, text.Length == 0 ? status : text));
        }
        if (!pending && infos.Count == 0 && overall.Equals("Cancelled", StringComparison.OrdinalIgnoreCase)) return new(operationId, "REJECTED", lines);
        return new(operationId, pending ? "IN_PROGRESS" : "COMPLETED", lines);
    }
}
