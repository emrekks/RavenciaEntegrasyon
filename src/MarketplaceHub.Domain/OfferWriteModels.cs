namespace MarketplaceHub.Domain;

// The desired / in flight / confirmed write state of one channel offer, a stock lane and a price lane (offer write model,
// plan of 5 Dec 2026, phase F0). F0 is a shadow: the price/stock pipeline writes this row after its own save and no send
// decision reads it. One row per offer (inventory.channel_offers), removed with it (ON DELETE CASCADE).
public sealed class OfferWriteState : IConcurrencyVersioned
{
    public Guid OfferId { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid VariantId { get; set; }
    // The address the desired values go to (barcode, merchant SKU or stock code) and the connection's platform.
    public string? Code { get; set; }
    public string? PlatformCode { get; set; }

    // STOCK lane (OfferWriteStateMachine).
    public required string StockMode { get; set; }
    public decimal? StockDesired { get; set; }
    public long StockDesiredVersion { get; set; }
    public string? StockSourceStamp { get; set; }
    public Guid? StockInFlightJobId { get; set; }
    public long? StockInFlightVersion { get; set; }
    public decimal? StockInFlightValue { get; set; }
    public DateTimeOffset? StockInFlightAt { get; set; }
    public string? StockInFlightPhase { get; set; }
    public decimal? StockConfirmed { get; set; }
    public required string StockConfirmedState { get; set; }
    public long? StockConfirmedVersion { get; set; }
    public DateTimeOffset? StockConfirmedAt { get; set; }
    public string? StockConfirmedCode { get; set; }
    public long? StockSuppressedThrough { get; set; }
    public string? StockRefusedHash { get; set; }
    public string? StockLastResult { get; set; }
    public string? StockLastErrorCode { get; set; }
    public bool StockOverlapPending { get; set; }

    // PRICE lane.
    public decimal? PriceDesiredSale { get; set; }
    public decimal? PriceDesiredList { get; set; }
    public string? PriceDesiredHash { get; set; }
    public bool PriceKnown { get; set; }
    public long PriceDesiredVersion { get; set; }
    public string? PriceSourceStamp { get; set; }
    public string? PriceHoldReason { get; set; }
    public Guid? PriceInFlightJobId { get; set; }
    public long? PriceInFlightVersion { get; set; }
    public decimal? PriceInFlightSale { get; set; }
    public decimal? PriceInFlightList { get; set; }
    public DateTimeOffset? PriceInFlightAt { get; set; }
    public string? PriceInFlightPhase { get; set; }
    public decimal? PriceConfirmedSale { get; set; }
    public decimal? PriceConfirmedList { get; set; }
    public required string PriceConfirmedState { get; set; }
    public long? PriceConfirmedVersion { get; set; }
    public DateTimeOffset? PriceConfirmedAt { get; set; }
    public string? PriceConfirmedCode { get; set; }
    public long? PriceSuppressedThrough { get; set; }
    public string? PriceRefusedHash { get; set; }
    public string? PriceLastResult { get; set; }
    public string? PriceLastErrorCode { get; set; }
    public bool PriceOverlapPending { get; set; }

    // What the nightly read saw (F0–F1: observation only, the confirmed values are not changed by it).
    public decimal? ObservedStock { get; set; }
    public decimal? ObservedSale { get; set; }
    public decimal? ObservedList { get; set; }
    public DateTimeOffset? ObservedAt { get; set; }
    public Guid? ObservedRunId { get; set; }

    // Whether either lane is due, as the state machine judged it at the last write.
    public bool NeedsSend { get; set; }
    public long Version { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

// Where the shadow's decision and the running pipeline's decision parted (F0–F2 measurement, kept 14 days). Kind is one of
// OfferWriteShadowDiffKinds; Fingerprint keeps one row per offer, kind and occasion (a trace is not written every pass).
public sealed class OfferWriteShadowDiff
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid OfferId { get; set; }
    public Guid? JobId { get; set; }
    public required string Kind { get; set; }
    public required string Fingerprint { get; set; }
    public string? Detail { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
