using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

// Opening and closing a product for sale ON ONE MARKETPLACE (owner, 16 Dec 2026), from the products page's platform mark and
// selection bar and from the Pazarama barcode panel. The panel product's own "Satışa Aç / Satışa Kapat" is another thing:
// it changes the card for every marketplace and goes nowhere near this.
//
// One way for every marketplace: products in, units out (SaleStatusUnit: what one call opens or closes), one PRODUCT_ARCHIVE
// job per click, one adapter call per unit (IProductPort.ArchiveAsync), then the marketplace's own list is read back. A
// marketplace joins with that adapter method and its row in SaleStatusPlatforms.

// WholeFamily: one marketplace product carries every colour card of a model, so a unit is that product (PTT AVM); otherwise a
// unit is one card's barcodes. CodeField: what the adapter's request names a unit's code. PausesPriceStock: a closed product
// takes no price or stock from the panel (its offers go INACTIVE) until it is opened again; off where they keep flowing while it
// is closed, and then what it still owes goes before its opening. ReportsSaleState: its product list says whether a product is on
// sale. LinkCode: where a variant link holds the code a unit sends. ClosesByArchive: closing archives the listing, so only an
// archived listing is closed as far as the panel's switch goes. ProductWriteReopens: how the panel's own product write opens a closed
// product unless told otherwise (PTT AVM's Active=true), so one closed from the panel is published without that
// (SaleStatusScope.KeptSaleStateAsync). ClosedTakesPriceStock: the marketplace is seen to take price and stock of a closed product,
// so a product pull that reads it closed does not stop its sends (SaleStatusScope.PulledOfferStatusAsync). ReadBatch: how many
// barcodes one read of its product list may name, where each barcode lists its own state (ReportsSaleState, not WholeFamily).
// MaxCodeLength: the longest code its request takes; a longer one is no code to send (counted, never cut).
public sealed record SaleStatusPlatform(string Code, bool WholeFamily, string CodeField, bool PausesPriceStock, bool ReportsSaleState,
    SaleStatusLinkCode LinkCode = SaleStatusLinkCode.ExternalId, bool ClosesByArchive = false, SaleStatusReopeningWrite ProductWriteReopens = SaleStatusReopeningWrite.None,
    bool ClosedTakesPriceStock = false,
    int ReadBatch = 1, int? MaxCodeLength = null)
{
    // ClosingReason: the reason the marketplace's list gives a listing the switch closed (Hepsiburada ByMerchant, n11 Suspended,
    // Shopify DRAFT); only that closure is the switch's, any other closure leaves it unknown. Where closing archives it is the
    // archive. Null: every closure beyond a stock of 0 is the switch's (PTT AVM, Pazarama).
    public string? ClosingReason { get; init; }
    public string? SwitchReason => ClosesByArchive ? ListingSaleState.Archived : ClosingReason;
    // StockBeforeOpening: where price and stock pause while closed, what the product owes goes before the opening (Trendyol's
    // archive; Hepsiburada, which opens no listing whose stock or price is 0); otherwise the opening goes first and the stock right
    // after (Pazarama, n11). Where they never pause it always goes first (R2).
    public bool StockBeforeOpening { get; init; }
    public bool SendsStockFirst => !PausesPriceStock || StockBeforeOpening;
    // StockSendOpens: a price and stock send opens a closed listing by itself (Hepsiburada FAQ 8). An opening that did not go
    // through may still be open there once its owed stock went, so its offers are paused again only when the list reads it closed;
    // a closing the list still shows open keeps its sends paused (resuming them would open it), and the owner looks.
    public bool StockSendOpens { get; init; }
    // OpenWhenUnmarked: its list names only the switch's closing (Shopify DRAFT) and no state of an open product, so a listed
    // product without a closure is open as far as the switch goes. Only the job's own read takes it so; the stored state stays
    // unknown unless the Online Store lists it (ACTIVE alone is no proof of sale on a sales channel: marketplace-docs/shopify.md
    // "Sale state", ShopifyCatalogSaleState).
    public bool OpenWhenUnmarked { get; init; }
    // ClosesAsDraft: closing takes the whole product back to a draft (Shopify), which the window tells.
    public bool ClosesAsDraft { get; init; }
    // NoCodePrefix: a link id that names the listing without the code a request sends (n11's "n11:{id}", an item read without a
    // stock code): no code, never guessed.
    public string? NoCodePrefix { get; init; }
    // What the owner calls a unit's code there, as in "Ürünün {mağaza} {CodeLabel} panelde yok".
    public string CodeLabel { get; init; } = "barkodu";
    // WholeFamily: the biggest product number its request takes (PTT AVM's UrunId is an xs:int, Shopify's product id 64-bit).
    public long MaxProductNumber { get; init; } = int.MaxValue;
    // ReadsByProductNumber: a whole-family product is read back by its own number (Shopify's "id:" search), not by its model code.
    public bool ReadsByProductNumber { get; init; }

    // What the listed sale state says of the panel's switch. A listing closed only because its stock is 0 is open as far as the
    // switch goes (owner, 6 Nov 2026: such a variant reads as on sale on every screen). Where the switch's closing has a reason of
    // its own (SwitchReason: Trendyol's archive), only that closure is closed; a block of the marketplace's own (blacklisted,
    // locked) or a closure without a reason says nothing of the switch, so it is unknown. Unknown stays unknown.
    public string? SwitchState(string? state, string? reason)
    {
        if (state == ListingSaleState.OffSale && reason == ListingSaleState.StockZero) return ListingSaleState.OnSale;
        if (SwitchReason is not { } closing || state != ListingSaleState.OffSale) return state;
        return reason == closing ? ListingSaleState.OffSale : null;
    }

    // The job's read of what the list shows now: SwitchState, and open for a listed product without a state where the list names
    // only the closing (OpenWhenUnmarked) and its own status says it is active (listedActive: Shopify's ACTIVE). Any other status
    // (UNLISTED, one Shopify adds later, none read) stays unknown.
    public string? ReadState(string? state, string? reason, bool? listedActive = null) =>
        state is null && OpenWhenUnmarked && listedActive == true ? ListingSaleState.OnSale : SwitchState(state, reason);

    // Whether a card shows the request as waiting for the list: where the list names only the closing (OpenWhenUnmarked), an opening
    // is done as far as it can tell once the list read the product with its own status active (ListingSaleState.ListedActive, kept
    // as the reason beside no state), and is then not shown as "being checked" or "not reported". Any other status (UNLISTED, none
    // read) keeps it shown, as the job's own read leaves it unconfirmed (ReadState).
    public bool ShowsRequest(string? request, string? listedState, string? listedReason) =>
        !(OpenWhenUnmarked && request == ListingSaleState.OnSale && listedState is null && listedReason == ListingSaleState.ListedActive);

    // A whole-family product's number as a request sends it: a positive whole number up to MaxProductNumber; a global id
    // ("gid://shopify/Product/8123456789012", as a publication answer stores it) is read as its number. Null when it names none.
    public string? ProductNumber(string? externalId)
    {
        var text = externalId?.Trim() ?? "";
        if (text.StartsWith("gid://", StringComparison.Ordinal) && text.Contains("/Product/", StringComparison.Ordinal)) text = text[(text.LastIndexOf('/') + 1)..];
        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0 && number <= MaxProductNumber
            ? number.ToString(CultureInfo.InvariantCulture)
            : null;
    }
}

// ExternalBarcode: the link keeps the marketplace's own variant id as ExternalId and the barcode a request names beside it.
public enum SaleStatusLinkCode { ExternalId, ExternalBarcode }

// How the panel'"'"'s own product write opens a closed product, so a product closed from the panel is published without it. ActiveFlag:
// the request carries the product'"'"'s Active flag (PTT AVM'"'"'s UpdateProductsV3), left out by PttAvmProductPayloadRules.KeepSaleState.
// StatusField: the request carries the product's status (Shopify's productSet "status":"ACTIVE"), left out by
// ShopifySaleStatus.KeepSaleState: productSet leaves an omitted field as it is.
public enum SaleStatusReopeningWrite { None, ActiveFlag, StatusField }

public static class SaleStatusPlatforms
{
    // The approved v2 list takes at most 50 barcodes a read ("barcodes", offline trendyol-api-son.md "Ürün Filtreleme - Onaylı
    // Ürün v2", ~10175).
    public const int TrendyolReadBatch = 50;
    // archive-state "barcode": at most 40 characters ("Ürün Arşivleme", Parametre Açıklamaları).
    public const int TrendyolMaxBarcodeLength = 40;

    public static readonly IReadOnlyList<SaleStatusPlatform> All =
    [
        // Trendyol closes by archiving (owner, 17 Dec 2026): PUT products/archive-state by barcode, at most 1,000 a request, its
        // result read by the batchRequestId (offline trendyol-api-son.md "Ürün Arşivleme"). An archived product is hidden on
        // Trendyol and not deleted; unarchived it is active again, on sale once it has stock. Whether a price and stock send
        // unarchives a product is not documented, so a closing pauses its offers (no send can open it behind the owner's back) and
        // an opening sends what it owes first, then unarchives (as PTT AVM does). Trendyol names no error for a price and stock
        // send to an archived barcode, so none is told apart: a send that does not get through leaves the product closed with its
        // reason.
        new(PlatformCodes.Trendyol, WholeFamily: false, "barcode", PausesPriceStock: true, ReportsSaleState: true, SaleStatusLinkCode.ExternalBarcode, ClosesByArchive: true, ReadBatch: TrendyolReadBatch,
            MaxCodeLength: TrendyolMaxBarcodeLength) { StockBeforeOpening = true },
        // PTT AVM takes price and stock of a closed product and keeps it closed (live 16 Dec 2026: 594 closed cards).
        new(PlatformCodes.PttAvm, WholeFamily: true, "productId", PausesPriceStock: false, ReportsSaleState: true, ProductWriteReopens: SaleStatusReopeningWrite.ActiveFlag,
            ClosedTakesPriceStock: true) { CodeLabel = "ürün numarası" },
        // Pazarama documents nothing about a closed product's price and stock, so they wait for the opening; its product list
        // never carried the sale state (marketplace-docs/pazarama.md).
        new(PlatformCodes.Pazarama, WholeFamily: false, "barcode", PausesPriceStock: true, ReportsSaleState: false),
        // Hepsiburada (owner, 18 Dec 2026): POST listings/merchantid/{m}/sku/{HepsiburadaSku}/deactivate or /activate, one listing a
        // call, answered at once with 200 and no body (offline hepsiburada-api-son.md "Listing Satışa Açma/Kapatma", OpenAPI
        // activateListing / deactivateListing ~5889). A listing closed so lists isSalable=false with deactivationReasons ByMerchant.
        // A price and stock send opens a closed listing (FAQ 8: "ürüne stok ve fiyat bilgisi besleyerek satışa açabilirsiniz"), so
        // they pause while it is closed; activate opens no listing whose stock or price is 0, so the opening sends what is owed first.
        new(PlatformCodes.Hepsiburada, WholeFamily: false, "sku", PausesPriceStock: true, ReportsSaleState: true)
            { ClosingReason = ListingSaleState.BySeller, StockBeforeOpening = true, StockSendOpens = true, CodeLabel = "SKU'su" },
        // n11 (owner, 18 Dec 2026): the product update task (POST ms/product/tasks/product-update) closes a SKU with status Suspended
        // ("ürünü satıştan çekmek için") and opens it with Active, at most 1,000 SKUs a task, its result read from the task details
        // (developer.n11.com "Ürün Bilgisi Güncelleme", read 18 Dec 2026). Its product query lists such a SKU status Suspended.
        // Whether n11 takes price and stock of a suspended SKU is not documented, so they pause and go right after the opening.
        new(PlatformCodes.N11, WholeFamily: false, "stockCode", PausesPriceStock: true, ReportsSaleState: true)
            { ClosingReason = ListingSaleState.Suspended, NoCodePrefix = "n11:", CodeLabel = "stok kodu" },
        // Shopify (owner, 17 Dec 2026): closing takes the product to DRAFT ("Taslağa al"), opening makes it ACTIVE, with productUpdate,
        // answered at once (offline shopify-admin-graphql-referans-son.md "productUpdate", ~47685). One Shopify product holds every
        // colour of a model, so the whole model goes. Price and stock writes do not touch the status, so they keep flowing; a
        // productSet carries "status":"ACTIVE", so a product closed from the panel is published without it.
        new(PlatformCodes.Shopify, WholeFamily: true, "productId", PausesPriceStock: false, ReportsSaleState: true, ProductWriteReopens: SaleStatusReopeningWrite.StatusField)
        {
            ClosingReason = ListingSaleState.Draft, OpenWhenUnmarked = true, ClosesAsDraft = true, CodeLabel = "ürün numarası", MaxProductNumber = long.MaxValue,
            ReadsByProductNumber = true
        }
    ];

    public static SaleStatusPlatform? Of(string? platformCode) =>
        All.FirstOrDefault(platform => string.Equals(platform.Code, platformCode?.Trim(), StringComparison.OrdinalIgnoreCase));

    // The adapter's request: {"items":[{"<CodeField>":"…","archived":true}]}; archived closes the product for sale.
    public static string Request(SaleStatusPlatform platform, IEnumerable<string> codes, bool close) =>
        new JsonObject { ["items"] = new JsonArray([.. codes.Select(code => (JsonNode)new JsonObject { [platform.CodeField] = code, ["archived"] = close })]) }.ToJsonString();

    // The adapter's side of Request: each code with whether it is to close, in order, each code once; null unless the body holds 1 to
    // max items, each a non-empty CodeField and an archived flag (the adapter then sends nothing).
    public static IReadOnlyList<(string Code, bool Close)>? ReadRequest(SaleStatusPlatform platform, string payloadJson, int max = 100)
    {
        try
        {
            if (JsonNode.Parse(payloadJson) is not JsonObject root || root["items"] is not JsonArray items || items.Count < 1 || items.Count > max) return null;
            var changes = new List<(string Code, bool Close)>();
            foreach (var node in items)
            {
                if (node is not JsonObject item || item[platform.CodeField] is not JsonValue code || !code.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text)
                    || item["archived"] is not JsonValue flag || !flag.TryGetValue<bool>(out var close)) return null;
                changes.Add((text.Trim(), close));
            }
            return changes.DistinctBy(change => change.Code, StringComparer.OrdinalIgnoreCase).Count() == changes.Count ? changes : null;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException) { return null; }
    }

    // The code a unit sends for one variant link; null when the link holds none, which is never guessed.
    public static string? CodeOf(SaleStatusPlatform platform, string externalId, string? externalBarcode)
    {
        var code = platform.LinkCode == SaleStatusLinkCode.ExternalBarcode ? externalBarcode : externalId;
        return string.IsNullOrWhiteSpace(code) || MarketplaceVariantLinkHealth.IsListingPlaceholder(code) || code.Trim().Length > platform.MaxCodeLength
            || platform.NoCodePrefix is { } none && code.Trim().StartsWith(none, StringComparison.Ordinal) ? null : code.Trim();
    }
}

// A sale-status call the marketplace answered at once (Hepsiburada's activate/deactivate, Shopify's productUpdate): the adapter puts
// each code's answer in the operation id, and the job reads it from there without asking the marketplace again.
public static class SaleStatusAnswers
{
    private const string Prefix = "sale-answered:";
    // A line's ErrorCode for a code the call never sent: it stopped before it (a refused sign-in, a quota, the panel's own circuit,
    // or two unclear answers in a row). Nothing of it was applied; the job asks it again as a unit of its own.
    public const string NotSentCode = "SALE_STATUS_NOT_SENT";

    // A not-sent line: why in Status, and how long to wait before asking again when the stop named it (a quota's Retry-After,
    // the panel's circuit) in ResultCodes as "wait=<seconds>".
    public static RemoteOperationLine NotSent(string code, string? why, TimeSpan? wait) =>
        new(code, false, null, NotSentCode, false, string.IsNullOrWhiteSpace(why) ? "Gönderilmedi." : $"Gönderilmedi: {why.Trim().TrimEnd('.')}.",
            ResultCodes: wait is { } span ? $"wait={Math.Max(1, (int)Math.Ceiling(span.TotalSeconds)).ToString(CultureInfo.InvariantCulture)}" : null);

    public static TimeSpan? WaitOf(RemoteOperationLine line) =>
        line.ResultCodes is { } codes && codes.StartsWith("wait=", StringComparison.Ordinal) && int.TryParse(codes[5..], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            ? TimeSpan.FromSeconds(seconds) : null;

    public static string Of(IReadOnlyList<RemoteOperationLine> lines) => Prefix + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(lines));

    // Null when the id is not one of these or cannot be read.
    public static RemoteOperationStatus? Read(string? operationId)
    {
        if (operationId is null || !operationId.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        try
        {
            return JsonSerializer.Deserialize<List<RemoteOperationLine>>(Convert.FromBase64String(operationId[Prefix.Length..])) is { } lines
                ? new RemoteOperationStatus(operationId, "COMPLETED", lines)
                : null;
        }
        catch (Exception exception) when (exception is FormatException or JsonException) { return null; }
    }
}

// The owner's last request for a listing, kept on its variant links (PanelSaleRequest, PanelSaleRequestedAt) beside what the
// marketplace lists (SaleState, SaleStateReadAt). Neither overwrites the other: the shown state is always the marketplace's.
public static class PanelSaleRequests
{
    public const string Checking = "CHECKING";
    public const string Confirmed = "CONFIRMED";
    public const string Different = "DIFFERENT";
    public const string Unreported = "UNREPORTED";

    // A read that disagrees this long after the request is a later change made on the marketplace itself, not the request's
    // outcome: the request says nothing any more. A request nobody could read this long is no longer "being checked".
    public static readonly TimeSpan Settling = TimeSpan.FromHours(24);

    public static string Of(bool close) => close ? ListingSaleState.OffSale : ListingSaleState.OnSale;

    // Null: no request, or one a later change on the marketplace left behind.
    public static string? Outcome(string? request, DateTimeOffset? requestedAt, string? saleState, DateTimeOffset? readAt, bool reportsSaleState, DateTimeOffset now)
    {
        if (request is null || requestedAt is not { } asked) return null;
        if (saleState is not null && readAt is { } read && read >= asked)
            return saleState == request ? Confirmed : read - asked <= Settling ? Different : null;
        return reportsSaleState && now - asked <= Settling ? Checking : Unreported;
    }

    // R3: the owner closed the listing from the panel and the marketplace did not list it on sale again later. No product
    // update, price or stock send may open it.
    public static bool ClosedFromPanel(string? request, DateTimeOffset? requestedAt, string? saleState, DateTimeOffset? readAt) =>
        request == ListingSaleState.OffSale && !(saleState == ListingSaleState.OnSale && readAt is { } read && requestedAt is { } asked && read - asked > Settling);
}

// One marketplace call of a sale-status job and what became of it. Key: the unit's own mark in the effect record. Codes: what is
// sent (PTT AVM's product number, Pazarama and Trendyol barcodes). ReadCode: what the marketplace's list is asked by afterwards. ProductIds:
// the panel cards under it. Label: what the owner knows it by (the model code).
public sealed record SaleStatusUnit(string Key, string Label, IReadOnlyList<string> Codes, string ReadCode, IReadOnlyList<Guid> ProductIds)
{
    // Null until the marketplace was asked: ACCEPTED, REFUSED, PARTIAL, UNCERTAIN, SUPERSEDED (a newer request names it) or
    // NOT_SENT (the job stopped before it; Message set: its price and stock did not get through, so it was not opened). PENDING:
    // the marketplace took the request and works on it (Trendyol's batch); OperationId reads its result, Sent names the codes it
    // carried (a code a newer request took over is not one of them).
    public string? Result { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? OperationId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<string>? Sent { get; init; }
    public string? Message { get; init; }
    public DateTimeOffset? AnsweredAt { get; init; }
    // The codes the marketplace accepted, refused and left unclear (one answer may hold all three: Pazarama).
    public IReadOnlyList<string> Accepted { get; init; } = [];
    public IReadOnlyList<SaleStatusCodeResult> Refused { get; init; } = [];
    public IReadOnlyList<SaleStatusCodeResult> Uncertain { get; init; } = [];
    // The panel's own records (links, offers, the stock send of an opening) follow the answer in a save of their own.
    public bool Applied { get; init; }
    public string? StockNote { get; init; }
    // The price and stock send an opening waits for (PTT AVM: what the product still owes goes first), and since when.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Guid? StockJobId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DateTimeOffset? StockSince { get; init; }
    // The variants whose offers this request paused (a closing, before it is sent) or brought back (an opening, before its stock goes)
    // where price and stock pause while closed: put back as they were when the marketplace did not do what was asked.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<Guid>? OffersMoved { get; init; }
    // What the marketplace's list said afterwards (PanelSaleRequests), null until a read named it; how many reads asked.
    public string? ReadBack { get; init; }
    public int ReadCount { get; init; }
    // The barcodes this round's read already found, with what they showed; the read goes on from the rest (a marketplace read
    // barcode by barcode or in batches: SaleStatusPlatform.ReadBatch) in the next slice of the same round. Emptied when the round ends.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyDictionary<string, string?>? Seen { get; init; }
    // Where a price and stock send opens a listing by itself (SaleStatusPlatform.StockSendOpens): the codes of an opening that did not
    // go through, whose brought-back offers wait for the list. Read closed, they are paused again; read open, they stay; until then
    // (or unknown) nothing moves. OpenAfterRefusal: those the list showed on sale all the same.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<string>? Recheck { get; init; }
    // The codes an answered call never sent (it stopped before them: SaleStatusAnswers.NotSentCode), until the job takes them off
    // this unit into one of their own, asked again with its own effect record (SaleStatusJobService.SplitUnsentAsync).
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<string>? Unsent { get; init; }
    // How long the job waits before it asks the split-off codes (the stop's own wait, or a pause after unclear answers): never in the
    // same turn, never into the dark. Seconds.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? UnsentWait { get; init; }
    // How often the owner started this unit again ("Manuel Yeniden Dene" after a refusal or a stop): each send has an effect record
    // of its own (a refusal inside an accepted answer left the earlier one behind).
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int Attempt { get; init; }
    // Not sent because its owed price and stock did not finish in time, while that send still goes (queued or running) to a listing it
    // opens by itself (SaleStatusPlatform.StockSendOpens): its offers stay, and the owner is told the send goes on.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool StockStillGoing { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<string>? OpenAfterRefusal { get; init; }
}

public sealed record SaleStatusCodeResult(string Code, string? ErrorCode, string? Message);

public static class SaleStatusUnitResults
{
    public const string Accepted = "ACCEPTED";
    public const string Refused = "REFUSED";
    public const string Partial = "PARTIAL";
    public const string Uncertain = "UNCERTAIN";
    public const string Superseded = "SUPERSEDED";
    public const string NotSent = "NOT_SENT";
    public const string Pending = "PENDING";
}

// It travels in a PRODUCT_ARCHIVE job and is told apart by SaleStatusBarcodes: the codes the owner knows the products by
// (barcodes, PTT AVM's product barcodes), which the job's detail lists. Units is absent on a job queued before 16 Dec 2026
// (one Pazarama call for its barcodes). WrittenAt: every unit was asked; ReadRound: how often the list was read since;
// ReopenedAt: the owner started the ended job again ("Manuel Yeniden Dene").
public sealed record SaleStatusJobPayload(Guid JobId, IReadOnlyList<string> SaleStatusBarcodes, bool Close, DateTimeOffset StartedAt,
    IReadOnlyList<SaleStatusUnit>? Units = null, DateTimeOffset? WrittenAt = null, int ReadRound = 0, DateTimeOffset? ReopenedAt = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    // What the job's detail says was asked; null for an archive job that is no sale request. It says "istendi": whether the
    // marketplace did it is the job's result.
    public static JobChangeView? ChangeOf(string jobType, string payloadJson)
    {
        if (jobType != MarketplaceJobTypes.ProductArchive) return null;
        try
        {
            if (JsonSerializer.Deserialize<SaleStatusJobPayload>(payloadJson, JsonOptions) is not { SaleStatusBarcodes: not null } payload) return null;
            return payload.Close
                ? new("Yapılan değişiklik", "Satışa kapatma", "Ürünün pazaryerinde satışa kapatılması istendi.")
                : new("Yapılan değişiklik", "Satışa açma", "Ürünün pazaryerinde satışa açılması istendi.");
        }
        catch (JsonException) { return null; }
    }
}

// Expected: what the window showed when the owner said yes (its colour cards count the ones that come along); a request that would
// now change anything else is refused, so a link or a state read meanwhile never widens what he confirmed.
public sealed record SaleStatusCommand(IReadOnlyList<Guid>? ProductIds, Guid ConnectionId, bool Close, SaleStatusExpected? Expected = null);

public sealed record SaleStatusExpected(int Models, int Cards, int Variants);

public sealed record SaleStatusPreviewRequest(IReadOnlyList<Guid>? ProductIds);

// What opening (or closing) would do to the selected models on one store. Each selected model is counted once: it changes, a
// request for it is on its way, it is there already, or it cannot be asked (BlockedReason says why).
public sealed record SaleStatusDirection(int Models, int Cards, int Variants, int ExtraCards, int WaitingModels, int AlreadyModels, int BlockedModels, string? BlockedReason);

// Ready false: the store takes no request now (NotReadyReason). WholeFamily: every colour card of a model goes together there.
// ClosesByArchive: closing archives the listing there. WithoutCodeVariants: linked variants of the selection whose link holds no
// code to send (a Trendyol link without its barcode): either request leaves them out, and the window says so. ClosesAsDraft:
// closing takes the product back to a draft there (Shopify). StockBeforeOpening: what a paused product owes goes before its opening
// (SaleStatusPlatform.StockBeforeOpening). CodeLabel: what the owner calls the code a request sends there ("barkodu", "stok kodu").
public sealed record SaleStatusConnection(Guid ConnectionId, string PlatformCode, string DisplayName, bool Ready, string? NotReadyReason, bool WholeFamily, bool PausesPriceStock,
    bool ReportsSaleState, int NotLinkedModels, SaleStatusDirection Open, SaleStatusDirection Close, bool ClosesByArchive, int WithoutCodeVariants, bool ClosesAsDraft,
    bool StockBeforeOpening, string CodeLabel);

public sealed record SaleStatusPreview(int ModelCount, int CardCount, IReadOnlyList<SaleStatusConnection> Connections);

public interface ISaleStatusService
{
    Task<ServiceResult<SaleStatusPreview>> PreviewAsync(Guid tenantId, SaleStatusPreviewRequest request, CancellationToken cancellationToken);
    Task<ServiceResult<Guid>> EnqueueAsync(Guid tenantId, Guid actorUserId, SaleStatusCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
}
