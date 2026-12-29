namespace MarketplaceHub.Infrastructure.Persistence;

// ISLEYICI-9 stage 2 (16 Nov 2026): the state of one run of a job (its counters, the product import's summary, the orders
// to read again, the read-record mode). It used to be thirty-odd fields of the processor, reset one by one in
// ResetTelemetry, and a field that reset missed (the re-read list, the read-record reasons) could carry over into the
// next job run by the same processor. ProcessAsync now starts every run with a new context.
// Kind: ORDER or RETURN (ReconciliationCatchKinds); Source: the tier's policy (or the job type when it named none).
internal sealed record ReconciliationCatchSource(string Kind, string JobType, string Source, Guid? JobId);

internal sealed class JobRunContext
{
    // The job this run belongs to (null for a run outside the queue): a brand list read that shrank retries only while its
    // job has tries left (ReferenceListShrinkRetry).
    public Guid? JobId { get; init; }
    // A reconciliation tier's own cursor (ReconciliationTierPolicy.TierResource): the run's telemetry is written to it as
    // well as to the flow's shared cursor. Null for every other job.
    public string? TierResource;
    // A reconciliation run: what a record it ADDS is logged as (ReconciliationCatch). Null for every other job, so an order
    // a return reconciliation builds from a claim is not logged as an order the order reads missed.
    public ReconciliationCatchSource? CatchSource;

    // Logs an order or claim this run just added, when the run is a reconciliation of that kind (saved with the record).
    public void NoteReconciliationCatch(MarketplaceHub.Infrastructure.Persistence.AppDbContext db, string kind, Guid tenantId, Guid connectionId, string externalId, Guid recordId, DateTimeOffset? marketplaceCreatedAt, DateTimeOffset insertedAt)
    {
        if (CatchSource is not { } source || source.Kind != kind) return;
        db.ReconciliationCatches.Add(MarketplaceHub.Application.ReconciliationCatchPolicy.Create(source.Kind, source.JobType, source.Source, source.JobId, tenantId, connectionId, externalId, recordId, marketplaceCreatedAt, insertedAt));
    }

    public int RequestCount;
    public int ReceivedCount;
    public int ChangedCount;
    public int InsertedCount;
    public int UpdatedCount;
    public int SkippedCount;
    public int FailedCount;
    // An open-order scan could not read an order or package (OpenOrderReadTally): its label says so, without a count.
    public bool OpenOrderReadFailed;
    public int RetryCount;
    public int RateLimitCount;
    public int ImportProcessedCount;
    public int ImportSkippedCount;
    public int ImportFailedCount;
    // A product import run reports to its cursor what the job reports (received, processed, skipped, failed), counted
    // over the whole import, not each product the pages brought as changed (audit 2026-11-06 O3).
    public bool ProductImportTelemetry;
    public int ImportReceivedCount;
    // Sizes (barcodes) Trendyol lists on an owner-edited card that a plain pull kept whole and did not add: the run's
    // count for the progress line, the last product's for its read record.
    public int UnaddedSizeCount;
    public int ProductUnaddedSizeCount;
    // The owner ticked "Mevcut Ürün Bilgilerini Güncelle" for this pull (rewriteUnchanged): a listing that did not change since its
    // last import is written over the panel's edits too.
    public bool RewriteUnchangedListings;
    // The result line of a product pull, by mode (owner, 12 Nov 2026): what the focused price/stock path changed, what
    // "Yeni Ürünleri Aktar" added, what "Ürün Eşleme" linked.
    public MarketplaceJobProcessor.ImportSummaryMode ImportSummaryMode;
    public readonly HashSet<Guid> PriceChangedVariantIds = [];
    // "Fiyat ve Stokları Güncelle": the panel prices a product's variants took, applied to the other connections' offers in
    // one query per product (CatalogImportService.FlushPanelRepricesAsync), and the connections' platforms, read once.
    public readonly Dictionary<Guid, PanelPriceOffers.PanelPriceChange> PendingPanelReprices = [];
    public Dictionary<Guid, string>? TenantPlatforms;
    public readonly HashSet<Guid> StockChangedVariantIds = [];
    public int UnchangedVariantCount;
    public int NewProductCount;
    public int NewSizeCount;
    public int AlreadyInPanelCount;
    public int ProductImportedNewVariantCount;
    public int MappedCount;
    public int AlreadyMappedCount;
    public int NoCounterpartCount;
    public int MappingConflictCount;

    // What one attempt at a model counts (CatalogImportService.ImportStagedModels), put back before the model is read again.
    public ModelCounts ModelCounters
    {
        get => new(ImportProcessedCount, ImportSkippedCount, AlreadyInPanelCount, NewProductCount, NewSizeCount, UnaddedSizeCount, UnchangedVariantCount,
            MappedCount, AlreadyMappedCount, NoCounterpartCount, MappingConflictCount, InsertedCount, UpdatedCount, SkippedCount);
        set => (ImportProcessedCount, ImportSkippedCount, AlreadyInPanelCount, NewProductCount, NewSizeCount, UnaddedSizeCount, UnchangedVariantCount,
            MappedCount, AlreadyMappedCount, NoCounterpartCount, MappingConflictCount, InsertedCount, UpdatedCount, SkippedCount) = value;
    }

    public readonly record struct ModelCounts(int Processed, int Skipped, int AlreadyInPanel, int NewProducts, int NewSizes, int UnaddedSizes, int UnchangedVariants,
        int Mapped, int AlreadyMapped, int NoCounterpart, int MappingConflicts, int Inserted, int Updated, int SkippedRows);
    // PTT AVM's Ürün Eşleme: what it linked, or in a preview would link (PttAvmProductMapping).
    public readonly PttAvmMappingTally PttAvmMapping = new();
    // "Eşleştirmeyi Dene" on an unmatched product: the variants it may link and why the others stayed; null in every other run.
    public ModelMatchRun? Match;

    // Every listing id the run's catalog pages gave (UnmatchedListingIssues).
    public readonly UnmatchedListingIssues.Seen ListingsSeen = new();
    // When the marketplace stock of the model group being finalized was read (K-2); null outside a catalog import.
    public DateTimeOffset? CatalogStockReadAt;
    // Trendyol orders an integrity check refused during this run (T2-O8), and orders of any marketplace stored with a
    // product line that could not be read; the order read hands them to its re-read list.
    public readonly HashSet<string> RereadOrderIds = new(StringComparer.Ordinal);
    public bool OrderRereadRan;
    // The packages (marketplace numbers) of accepted orders whose own quantities were refused: their stored state is from an
    // earlier read. The check of an unclear action starts it afresh before its read (ExternalEffectReconcileService).
    public readonly HashSet<string> RefusedPackageIds = new(StringComparer.Ordinal);
    // Whether this run records what it read (Çekilen Kayıtlar) and under which kind, and why the return being stored
    // was skipped or failed.
    public bool ReadRecordingEnabled;
    public string ReadRecordingKind = "ORDER";
    public string? ReadReturnSkipReason;
    public string? ReadReturnFailReason;
    // ISLEYICI-9 stage 3a: the records this run read (Çekilen Kayıtlar), flushed to the job by the processor.
    public readonly MarketplaceHub.Application.JobReadRecorder ReadRecorder = new();
    // The bell's new-order notifications (NewOrderNoticePolicy): whether this run raises them (off outside a job run, for
    // the activation's first import and for full reads), its own id, and the orders it created by store. NewOrderNotice
    // writes them once at the end of the run.
    public bool NewOrderNotices;
    public Guid NewOrderNoticeRunId = Guid.CreateVersion7();
    public readonly Dictionary<Guid, HashSet<Guid>> NewOrderIdsByConnection = [];
    // Whether each store's order read had completed once before this run noted its first order (stored cursor state).
    public readonly Dictionary<Guid, bool> NewOrderNoticeCaughtUp = [];

    public void NoteNewOrder(Guid connectionId, Guid orderId)
    {
        if (!NewOrderNotices) return;
        if (!NewOrderIdsByConnection.TryGetValue(connectionId, out var ids)) NewOrderIdsByConnection[connectionId] = ids = [];
        ids.Add(orderId);
    }

    // The bell's "Sipariş İptal Edildi" (CancelledOrderNoticePolicy): the orders this run cancelled whole, and those it
    // cancelled in part, by store, under the same run switch and catch-up rule. CancelledOrderNotice writes them at the end.
    public readonly Dictionary<Guid, HashSet<Guid>> CancelledOrderIdsByConnection = [];
    public readonly Dictionary<Guid, HashSet<Guid>> PartlyCancelledOrderIdsByConnection = [];
    // The idempotency keys of the stock movements this run planned that put an order line's units back into panel stock
    // (positive ORDER_RECEIVED, OrderIngestionService.ProjectOrderReservations). CancelledOrderNotice reads the stored
    // ledger rows of these keys to say whether a cancellation returned units to stock.
    public readonly HashSet<string> RestoredStockMovementKeys = new(StringComparer.Ordinal);

    // Transitions seen in this run that wait for this run's own save to store them (OrderIngestionService.NotePending):
    // the rows that must be written, and what they announce once they are.
    public enum OrderNoticeKind { New, Cancelled, PartlyCancelled }
    public sealed record PendingOrderNotice(Guid ConnectionId, Guid OrderId, OrderNoticeKind Kind, IReadOnlyList<object> Entities);
    public readonly List<PendingOrderNotice> PendingOrderNotices = [];

    public void NoteCancelledOrder(Guid connectionId, Guid orderId, bool whole)
    {
        if (!NewOrderNotices) return;
        var byConnection = whole ? CancelledOrderIdsByConnection : PartlyCancelledOrderIdsByConnection;
        if (!byConnection.TryGetValue(connectionId, out var ids)) byConnection[connectionId] = ids = [];
        ids.Add(orderId);
    }

    // ISLEYICI-9 stage 3a: the run's request and record counts, kept here so a service working for the run (order,
    // return or catalog ingestion) counts into the same run as the processor.
    public void TrackRequest() => RequestCount++;

    public void TrackReceived(bool changed = true)
    {
        ReceivedCount++;
        GatewayRefusalsInARow = 0;
        if (changed) ChangedCount++;
        else SkippedCount++;
    }

    public void TrackSkipped() => SkippedCount++;

    // Tenant plan 5.2: a loop that reads its orders one by one went on asking after the marketplace's gateway had turned it away, one refused
    // request for each order left (seen 23 in one scan). After so many refusals in a row it stops and leaves the rest unread; a gateway that
    // passes some calls and stops the next is asked on, and so is one that answers a page of another status (PTT AVM's server fault for one
    // order, which would hold the orders behind it for good). While the limits are only counted (Tenants:Quotas) the log says where it would stop.
    internal const int GatewayRefusalsBeforeStop = 3;
    public int GatewayRefusalsInARow;

    // The marketplace answered without a record ("not found").
    public void TrackAnswered() => GatewayRefusalsInARow = 0;

    public bool StopsAtGateway(AppDbContext db, Guid tenantId)
    {
        if (GatewayRefusalsInARow < GatewayRefusalsBeforeStop || db.Quotas is not { } quotas) return false;
        quotas.TellWouldStopAtGateway(tenantId);
        return quotas.Enforces;
    }

    public void TrackResultFailure(MarketplaceHub.Application.AdapterError? error)
    {
        FailedCount++;
        GatewayRefusalsInARow = error?.HttpStatus == 403 && MarketplaceHub.Application.PlatformBlockPolicy.IsGatewayBlock(error.Code) ? GatewayRefusalsInARow + 1 : 0;
        if (error?.Class == MarketplaceHub.Application.AdapterErrorClass.RateLimit) RateLimitCount++;
        if (error?.Class is MarketplaceHub.Application.AdapterErrorClass.TransientNetwork or MarketplaceHub.Application.AdapterErrorClass.RateLimit or MarketplaceHub.Application.AdapterErrorClass.Remote5xx) RetryCount++;
    }
}
