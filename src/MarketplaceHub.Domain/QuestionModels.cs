namespace MarketplaceHub.Domain;

public sealed class MarketplaceQuestion : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public required string ExternalQuestionId { get; set; }
    public required string Kind { get; set; }
    public required string Status { get; set; }
    public required string QuestionText { get; set; }
    public string? ProductName { get; set; }
    public string? ProductImageUrl { get; set; }
    public string? ProductSku { get; set; }
    public string? ProductBarcode { get; set; }
    public string? ProductModelCode { get; set; }
    // The marketplace's own product id (n11 productId): links the question to the panel product when it carries no codes.
    public string? ProductExternalId { get; set; }
    // The subject line the customer gave the question (n11 questionSubject), kept apart from the question itself.
    public string? QuestionSubject { get; set; }
    public string? ProductUrl { get; set; }
    public string? CustomerName { get; set; }
    // The marketplace's own number for the customer who asked (Trendyol customerId), so a customer's earlier questions
    // can be shown with a new one; null where the marketplace does not send one.
    public string? CustomerKey { get; set; }
    public string? ExternalOrderNumber { get; set; }
    public string? HistoryJson { get; set; }
    public string? PendingAnswerText { get; set; }
    public string? AnswerSubmissionStatus { get; set; }
    public string? AnswerSubmissionKey { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? LastRemoteModifiedAt { get; set; }
    public DateTimeOffset LastSyncedAt { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class MarketplaceQuestionTemplate : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string Title { get; set; }
    public required string Text { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; } = 1;
}

public sealed class MarketplaceQuestionSyncState : IConcurrencyVersioned
{
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    public bool HistoryImported { get; set; }
    public DateTimeOffset? HistoryStartedAt { get; set; }
    public string ProgressStatus { get; set; } = "IDLE";
    public int ImportedCount { get; set; }
    public int HistoryStatusIndex { get; set; }
    public int HistoryKindIndex { get; set; }
    public int HistoryWindowIndex { get; set; }
    public int HistoryPageIndex { get; set; }
    public DateTimeOffset? LastRunStartedAt { get; set; }
    public DateTimeOffset? LastSuccessAt { get; set; }
    public string? LastError { get; set; }
    public long Version { get; set; } = 1;
}
