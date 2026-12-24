namespace MarketplaceHub.Application;

// POST /variants/bulk-writes: many variants' writes in one request, written in a few transactions instead of one request
// (and one transaction) per write (owner report 19 Dec 2026: 511 panel prices of one model over six following
// marketplaces, 3.086 writes in 11 requests, took 70 s). A row names a variant and what to write to it:
// - PanelPrice: the panel's own Liste / Satış Fiyatı at the variant's version as loaded (PATCH /variants/{id}/default-prices).
//   Both prices go together; CostPrice is the next field of this part (one version check for the variant's own fields).
// - Stock: the MAIN on-hand set by hand against the on-hand the screen read (PUT /inventory/{variantId}/on-hand); Relative
//   when it is an amount added or taken (StockSetCommand).
// - Offers: the variant's channel offers at their versions (PATCH /channel-offers/{id}): the followers of a panel price,
//   or one marketplace's own price. A refused panel price skips the offers of its row, as the window's cell always did.
// Every write keeps the rules, answers, change-log, audit and queued marketplace sends of its single request; a refused
// write never stops the others (see VariantBulkWriteService for the order and the transactions).
public sealed record VariantBulkWriteCommand(IReadOnlyList<VariantBulkWriteRow>? Rows, string? Reason = null);
public sealed record VariantBulkWriteRow(Guid VariantId, VariantBulkPanelPrice? PanelPrice = null, VariantBulkStock? Stock = null, IReadOnlyList<VariantBulkOfferWrite>? Offers = null);
public sealed record VariantBulkPanelPrice(long ExpectedVersion, decimal ListPrice, decimal SalePrice);
public sealed record VariantBulkStock(decimal OnHand, decimal ExpectedOnHand, bool Relative = false);
public sealed record VariantBulkOfferWrite(Guid OfferId, long ExpectedVersion, UpdateChannelOfferCommand? Command);

// One answer a row, in the order sent: PanelPrice and Stock are null when the row had none; Offers holds one answer per offer
// sent, none when the row's panel price was refused. Status is the one the single request answers (200, or its error's
// status) with its code and message; Version is the variant's (panel price), the inventory item's (stock) or the offer's.
public sealed record VariantBulkWriteView(IReadOnlyList<VariantBulkRowResult> Rows);
public sealed record VariantBulkRowResult(Guid VariantId, VariantBulkWriteResult? PanelPrice, VariantBulkWriteResult? Stock, IReadOnlyList<VariantBulkWriteResult> Offers);
public sealed record VariantBulkWriteResult(Guid Id, int Status, string? Code, string? Message, long? Version)
{
    public static VariantBulkWriteResult Ok(Guid id, long? version) => new(id, 200, null, null, version);
    public static VariantBulkWriteResult Of(Guid id, ServiceError error) => new(id, error.Status, error.Code, error.Message, null);
}

public interface IVariantBulkWriteService
{
    // The body is checked whole before any write: a malformed or oversized request is refused (Error) and nothing is written.
    Task<ServiceResult<VariantBulkWriteView>> WriteAsync(Guid tenantId, Guid userId, VariantBulkWriteCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
}
