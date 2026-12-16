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
// takes no price or stock from the panel (its offers go INACTIVE) until it is opened again; off where the marketplace is known to
// take them while closed, so an opening finds them current. ReportsSaleState: its product list says whether a product is on sale.
public sealed record SaleStatusPlatform(string Code, bool WholeFamily, string CodeField, bool PausesPriceStock, bool ReportsSaleState);

public static class SaleStatusPlatforms
{
    public static readonly IReadOnlyList<SaleStatusPlatform> All =
    [
        // PTT AVM takes price and stock of a closed product and keeps it closed (live 16 Dec 2026: 594 closed cards).
        new(PlatformCodes.PttAvm, WholeFamily: true, "productId", PausesPriceStock: false, ReportsSaleState: true),
        // Pazarama documents nothing about a closed product's price and stock, so they wait for the opening; its product list
        // never carried the sale state (marketplace-docs/pazarama.md).
        new(PlatformCodes.Pazarama, WholeFamily: false, "barcode", PausesPriceStock: true, ReportsSaleState: false)
    ];

    public static SaleStatusPlatform? Of(string? platformCode) =>
        All.FirstOrDefault(platform => string.Equals(platform.Code, platformCode?.Trim(), StringComparison.OrdinalIgnoreCase));

    // The adapter's request: {"items":[{"<CodeField>":"…","archived":true}]}; archived closes the product for sale.
    public static string Request(SaleStatusPlatform platform, IEnumerable<string> codes, bool close) =>
        new JsonObject { ["items"] = new JsonArray([.. codes.Select(code => (JsonNode)new JsonObject { [platform.CodeField] = code, ["archived"] = close })]) }.ToJsonString();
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
// sent (PTT AVM's product number, Pazarama barcodes). ReadCode: what the marketplace's list is asked by afterwards. ProductIds:
// the panel cards under it. Label: what the owner knows it by (the model code).
public sealed record SaleStatusUnit(string Key, string Label, IReadOnlyList<string> Codes, string ReadCode, IReadOnlyList<Guid> ProductIds)
{
    // Null until the marketplace was asked: ACCEPTED, REFUSED, PARTIAL, UNCERTAIN, SUPERSEDED (a newer request names it) or
    // NOT_SENT (the job stopped before it; Message set: its price and stock did not get through, so it was not opened).
    public string? Result { get; init; }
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
    // What the marketplace's list said afterwards (PanelSaleRequests), null until a read named it; how many reads asked.
    public string? ReadBack { get; init; }
    public int ReadCount { get; init; }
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
public sealed record SaleStatusConnection(Guid ConnectionId, string PlatformCode, string DisplayName, bool Ready, string? NotReadyReason, bool WholeFamily, bool PausesPriceStock,
    bool ReportsSaleState, int NotLinkedModels, SaleStatusDirection Open, SaleStatusDirection Close);

public sealed record SaleStatusPreview(int ModelCount, int CardCount, IReadOnlyList<SaleStatusConnection> Connections);

public interface ISaleStatusService
{
    Task<ServiceResult<SaleStatusPreview>> PreviewAsync(Guid tenantId, SaleStatusPreviewRequest request, CancellationToken cancellationToken);
    Task<ServiceResult<Guid>> EnqueueAsync(Guid tenantId, Guid actorUserId, SaleStatusCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
}
