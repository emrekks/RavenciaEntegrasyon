namespace MarketplaceHub.Infrastructure.Persistence;

// Offer write model, phase F1: the save of a polled answer, with the model's mirror when its switch is on (OfferWriteMirrorSave).
internal sealed partial class PriceStockService
{
    private Task SaveResultsAsync(Guid tenantId, Guid connectionId, Guid jobId, IReadOnlyDictionary<Guid, OfferLaneVerdict>? verdicts, CancellationToken cancellationToken) =>
        OfferWriteMirrorSave.SaveAsync(db, shadow, tenantId, connectionId, jobId, verdicts, cancellationToken);
}
