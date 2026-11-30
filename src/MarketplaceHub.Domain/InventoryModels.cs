namespace MarketplaceHub.Domain;

public enum ReservationStatus { Active, Released }

public readonly record struct Money(decimal Amount, string Currency)
{
    public static Money Create(decimal amount, string currency)
    {
        if (currency.Length != 3 || currency.Any(character => character is < 'A' or > 'Z'))
            throw new ArgumentException("Currency must be an uppercase ISO 4217 code.", nameof(currency));
        return new Money(decimal.Round(amount, 4, MidpointRounding.ToEven), currency);
    }
}

public static class InventoryProjection
{
    public static decimal Available(decimal onHand, decimal reserved) => Math.Max(0m, onHand - reserved);
    public static decimal ChannelPublishable(decimal available, decimal safetyStock) => Math.Max(0m, available - safetyStock);
}

public sealed class ConnectionInventoryPolicy
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public required string AuthorityMode { get; set; }
    public required string ReservationMode { get; set; }
    public required string ReserveOnStatuses { get; set; }
    public required string ReleaseOnStatuses { get; set; }
    public bool NegativeStockAllowed { get; set; }
    public decimal DefaultSafetyStock { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class InventoryLocation
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string Code { get; set; }
    public required string Name { get; set; }
    public required string Status { get; set; }
    public int Priority { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class ConnectionLocationMapping
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid LocationId { get; set; }
    public required string ExternalLocationId { get; set; }
    public required string Status { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class InventoryItem
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid VariantId { get; set; }
    public required string LocationCode { get; set; }
    public decimal OnHand { get; set; }
    public decimal Reserved { get; set; }
    public decimal Available { get; set; }
    public decimal? ObservedRemoteQuantity { get; set; }
    public DateTimeOffset? ObservedRemoteAt { get; set; }
    public long ProjectionVersion { get; set; } = 1;
    public DateTimeOffset? ReconciledAt { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class StockLedgerEntry
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid InventoryItemId { get; set; }
    public required string MovementType { get; set; }
    public decimal QuantityDelta { get; set; }
    public required string SourceType { get; set; }
    public required string SourceId { get; set; }
    public required string SourceEventId { get; set; }
    public required string IdempotencyKey { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
    public Guid? ActorUserId { get; set; }
    public required string CorrelationId { get; set; }
}

public sealed class StockReservation
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid InventoryItemId { get; set; }
    public required string SourceType { get; set; }
    public required string SourceId { get; set; }
    public decimal Quantity { get; set; }
    public ReservationStatus Status { get; set; } = ReservationStatus.Active;
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? ReleasedAt { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class ChannelOffer
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid VariantId { get; set; }
    public decimal ListPrice { get; set; }
    public decimal SalePrice { get; set; }
    public required string Currency { get; set; }
    public decimal VatRate { get; set; }
    public required string VatInclusion { get; set; }
    public required string RoundingMode { get; set; }
    public decimal SafetyStock { get; set; }
    public required string Status { get; set; }
    public long PriceVersion { get; set; } = 1;
    public string? LastPriceHash { get; set; }
    public long? LastStockProjectionVersion { get; set; }
    // The values the marketplace confirmed for this offer's last send, and the code they went to. The version marks
    // above move on every reservation or price edit; these say whether the marketplace already holds the values, so a
    // new version carrying the same values is not sent again (Trendyol refuses an identical request for 15 minutes).
    // A field not sent keeps the value of the send before; a null value was never confirmed.
    public string? LastSentCode { get; set; }
    public decimal? LastSentQuantity { get; set; }
    public decimal? LastSentSalePrice { get; set; }
    public decimal? LastSentListPrice { get; set; }
    public DateTimeOffset? LastSentAt { get; set; }
    // The product editor's and quick edit's "Özel Fiyat" choice for this offer: true sells at the panel (main) price, so a
    // panel price saved in the panel is written here too; false keeps the offer's own price. Null was never chosen: the
    // screens then read it from the prices (an offer at the panel price follows it, any other price is its own).
    public bool? FollowsPanelPrice { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class ChannelInventoryObservation
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid VariantId { get; set; }
    public Guid? LocationId { get; set; }
    public required string ExternalLocationId { get; set; }
    public decimal Quantity { get; set; }
    public DateTimeOffset ObservedAt { get; set; }
    // The stock check's observation before this one (StockCheckPolicy: a difference counts after two reads in a row);
    // null on the first read and on the other writers' rows (the Shopify import's location rows).
    public decimal? PreviousQuantity { get; set; }
    public DateTimeOffset? PreviousObservedAt { get; set; }
    public long Version { get; set; } = 1;
}

// The stock difference control (Stok Farkı Kontrolü): one current row per connection and panel variant with what the last
// stock check compared. Reads only: nothing here is ever sent to a marketplace or written into the panel's stock.
public sealed class ChannelStockComparison
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid VariantId { get; set; }
    // StockCheckStates: MATCH, PENDING (seen once), DIFFERENT (seen on two reads in a row), HELD, NOT_COMPARABLE.
    public required string State { get; set; }
    // StockCheckDirections: MARKETPLACE_HIGHER, MARKETPLACE_LOWER, PASSIVE; null without a difference.
    public string? Direction { get; set; }
    // Why the row is held or cannot be compared (StockCheckReasons); null otherwise.
    public string? Reason { get; set; }
    public decimal? MarketplaceQuantity { get; set; }
    public decimal? PanelQuantity { get; set; }
    public decimal? Difference { get; set; }
    // The last read of the listing (written by the page that read it) and the read the last comparison worked from.
    public DateTimeOffset ObservedAt { get; set; }
    public DateTimeOffset? ComparedObservedAt { get; set; }
    public DateTimeOffset ComparedAt { get; set; }
    // What the read itself said makes the row incomparable (MARKETPLACE_FULFILLED, MULTI_LOCATION, NO_STOCK_IN_ANSWER).
    public string? ReadNote { get; set; }
    // The observation time of the first read in the current run of reads that showed the difference.
    public DateTimeOffset? DifferentSince { get; set; }
    public int ConsecutiveDifferentReads { get; set; }
    // The code the listing was matched by and the marketplace's sale state, as the read gave them.
    public string? ExternalCode { get; set; }
    public string? SaleState { get; set; }
    public long Version { get; set; } = 1;
}

// A listing the stock check read but could not tie to exactly one panel variant: kept for the "Eşleşmeyen İlan" list,
// never dropped and never guessed. One row per connection and listing code; a listing matched later leaves the list.
public sealed class ChannelUnmatchedListing
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public required string ExternalCode { get; set; }
    public string? Barcode { get; set; }
    public string? Sku { get; set; }
    public string? Title { get; set; }
    public decimal? Quantity { get; set; }
    // NO_LINK (no panel variant carries one of its codes) or AMBIGUOUS (more than one does).
    public required string Reason { get; set; }
    public DateTimeOffset ObservedAt { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class ChannelPriceHistory
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid OfferId { get; set; }
    public long PriceVersion { get; set; }
    public decimal ListPrice { get; set; }
    public decimal SalePrice { get; set; }
    public required string Currency { get; set; }
    public required string Reason { get; set; }
    public required string ActorSource { get; set; }
    public DateTimeOffset EffectiveAt { get; set; }
}
