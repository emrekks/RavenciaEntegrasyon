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

public sealed class ConnectionInventoryPolicy : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public required string AuthorityMode { get; set; }
    // ReservationMode, ReserveOnStatuses and ReleaseOnStatuses are stored columns with no effect: no order holds a reservation, it
    // takes its units from stock when it is read (OrderInventoryStockPolicy).
    public required string ReservationMode { get; set; }
    public required string ReserveOnStatuses { get; set; }
    public required string ReleaseOnStatuses { get; set; }
    public bool NegativeStockAllowed { get; set; }
    public decimal DefaultSafetyStock { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class InventoryLocation : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string Code { get; set; }
    public required string Name { get; set; }
    public required string Status { get; set; }
    public int Priority { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class ConnectionLocationMapping : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid LocationId { get; set; }
    public required string ExternalLocationId { get; set; }
    public required string Status { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class InventoryItem : IConcurrencyVersioned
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

public sealed class StockReservation : IConcurrencyVersioned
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

public sealed class ChannelOffer : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid VariantId { get; set; }
    public decimal ListPrice { get; set; }
    public decimal SalePrice { get; set; }
    public required string Currency { get; set; }
    // The rate the row was opened or imported with, null when neither the model nor the marketplace gave one (never a guessed 0).
    // No send reads it: every request carries the model's rate (OfferModelVat). It is only part of the price mark (LastPriceHash).
    public decimal? VatRate { get; set; }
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
    // The own price the product file gave while Özel Fiyat was off (owner, 24 Dec 2026): it is kept, never sent, while the offer sells
    // at the panel price; the screens offer it when Özel Fiyat is turned on. Both set or both null; null once the own price is in force.
    public decimal? OwnSalePrice { get; set; }
    public decimal? OwnListPrice { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class ChannelInventoryObservation : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public Guid VariantId { get; set; }
    public Guid? LocationId { get; set; }
    public required string ExternalLocationId { get; set; }
    public decimal Quantity { get; set; }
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
