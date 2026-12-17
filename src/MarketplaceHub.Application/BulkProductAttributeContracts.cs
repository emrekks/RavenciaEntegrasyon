namespace MarketplaceHub.Application;

// One category attribute (Materyal) of whole models: the publish card's and the bulk publish window's "eksik bilgi" window
// (owner, 17 Dec 2026). One item with every model's products is one value for all, one item per model is a value per model;
// both in one request. Only that attribute is written, on every colour card of each model; nothing is sent to a marketplace.

/// <summary>One value as the product editor saves it: a selection value's id, or a typed text, number or yes/no. Exactly one is filled.</summary>
public sealed record BulkProductAttributeValue(Guid? ValueId = null, string? TextValue = null, decimal? NumberValue = null, bool? BooleanValue = null);

/// <summary>The products (any colour card stands for its model) that take these values; more than one value only for a multiple choice.</summary>
public sealed record BulkProductAttributeItem(IReadOnlyList<Guid>? ProductIds, IReadOnlyList<BulkProductAttributeValue>? Values);

public sealed record BulkProductAttributeCommand(Guid AttributeId, IReadOnlyList<BulkProductAttributeItem>? Items);

/// <summary>A model left as it was. ProductIds: the products of the request that stand for it. Code: CATEGORY_MISMATCH, VALUES_DIFFER, ALREADY_FILLED (a colour card holds another value; the message names it) or CHANGED_MEANWHILE.</summary>
public sealed record BulkProductAttributeFailure(string Model, string Code, string Message, IReadOnlyList<Guid> ProductIds);

/// <summary>UpdatedCount and UnchangedCount count colour cards, ModelCount the models whose cards now hold the value.</summary>
public sealed record BulkProductAttributeResult(int UpdatedCount, int UnchangedCount, int ModelCount, IReadOnlyList<BulkProductAttributeFailure> Failures);
