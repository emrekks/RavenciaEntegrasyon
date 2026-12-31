namespace MarketplaceHub.Domain;

// Pazaryeri Karşılaştırması (owner, 30 Nov 2026): a comparison the owner starts by hand for one marketplace and the fields
// he picks. One run reads the marketplace's catalog once and stores what it found; nothing is sent to a marketplace and
// nothing in the panel changes. A connection keeps its recent runs as history (MarketplaceComparisonRetention).
public sealed class MarketplaceComparisonRun : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid ConnectionId { get; set; }
    // The runs started together (one window, several marketplaces) share this.
    public Guid BatchId { get; set; }
    public Guid? RequestedByUserId { get; set; }
    // ALL (every product) or MODELS (Ürünler › Pazaryeriyle Karşılaştır: the models in ScopeModelIds only).
    public required string Scope { get; set; }
    // MODELS: the chosen models (product_models ids), a comma list.
    public string? ScopeModelIds { get; set; }
    // The fields compared, a comma list of MarketplaceComparisonFields.
    public required string Fields { get; set; }
    // PENDING, RUNNING, COMPLETED, FAILED, CANCELLED.
    public required string Status { get; set; }
    public Guid? JobId { get; set; }
    public string? NextCursor { get; set; }
    public int PagesRead { get; set; }
    public int? TotalListings { get; set; }
    public int ListingsRead { get; set; }
    public int Same { get; set; }
    public int Different { get; set; }
    public int Unmatched { get; set; }
    // Null when not computed: a run cancelled or failed before its last page cannot say what the marketplace lacks.
    public int? Missing { get; set; }
    // Differences on listings the stock send skips (a link the marketplace does not hold, an archived or closed listing).
    public int Skipped { get; set; }
    // A panel offer that is not active (or none) on a listing the read found: both values shown, nothing sent.
    public int PassiveOffer { get; set; }
    // Further listings of a variant that already has one (the first read is compared, these are named beside it).
    public int SecondListing { get; set; }
    // Linked variants whose only listing is awaiting approval or was rejected (named by that state, never missing).
    public int NotApproved { get; set; }
    public int Unreadable { get; set; }
    // How often a read by position saw its list move under it (MarketplaceComparisonPolicy.ReadByPosition): a listing read
    // again (dropped, never its own second listing) or a total that changed between pages; also a page that came with issues (a
    // product or PTT AVM's variant list the adapter could not read). Above 0, a linked variant the read
    // did not see is unknown (MarketplaceComparisonNotes.ListShifted), never "Pazaryerinde Yok".
    public int ListShifts { get; set; }
    public string? Error { get; set; }
    public bool CancelRequested { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    // When the retention removed this run's detailed rows (MarketplaceComparisonRetention); its summary figures stay.
    public DateTimeOffset? RowsPurgedAt { get; set; }
    // Why the run was made (MarketplaceComparisonPurposes): null for one the owner started; NIGHTLY_READ or NIGHTLY_VERIFY
    // for the read and the proof of a nightly reconciliation run (ReconcileRunId), OFFER_PRICES
    // for the price read before many late offers open (LateOfferPrices). Each purpose keeps its own history.
    public string? Purpose { get; set; }
    public Guid? ReconcileRunId { get; set; }
    public long Version { get; set; } = 1;
}

// One result line of a run: a compared field of a panel variant (Outcome SAME, DIFFERENT, SKIPPED or UNREADABLE), a listing no
// panel variant carries (UNMATCHED) or a linked panel variant the marketplace did not list (MISSING).
public sealed class MarketplaceComparisonRow
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid RunId { get; set; }
    public required string Outcome { get; set; }
    public string? Field { get; set; }
    // Stock only: MARKETPLACE_HIGHER or MARKETPLACE_LOWER.
    public string? Direction { get; set; }
    // No foreign key: a variant deleted later leaves its stored result as it was read.
    public Guid? VariantId { get; set; }
    public Guid? ProductId { get; set; }
    public string? ModelCode { get; set; }
    public string? Sku { get; set; }
    public string? Barcode { get; set; }
    public string? Title { get; set; }
    public string? PanelValue { get; set; }
    public string? MarketplaceValue { get; set; }
    public decimal? Difference { get; set; }
    public string? Note { get; set; }
    public string? ExternalCode { get; set; }
    // An ambiguous listing: the panel variants it could be (comma list); none of them counts as missing on the marketplace.
    public string? RelatedVariantIds { get; set; }
    // The result list groups by model (brand + model code: the panel model, ModelId) and by colour inside it; a listing
    // without a panel match groups by the marketplace's own model code and colour.
    public Guid? ModelId { get; set; }
    public string? Brand { get; set; }
    public string? Colour { get; set; }
    public string? Size { get; set; }
    // A compared row: how fit its listing is to be the variant's compared one (MarketplaceComparisonJob.PrimaryRank).
    public int? PrimaryRank { get; set; }
    // A compared row: every compared field's cell (MarketplaceComparisonCell list, JSON); the stock cell is also in
    // PanelValue, MarketplaceValue, Difference and Direction (totals, order).
    public string? Cells { get; set; }
    // The fields that differ, wrapped in commas (",STOCK,SALE_PRICE,") so one field matches exactly.
    public string? DifferingFields { get; set; }
}

// An hourly check's read (PRF-011): its "same" results are never stored as rows; each page that found some keeps them here
// in one record (the variant, its listing's rank and code, the marketplace stock and the cells, JSON), only for what the
// read and its cycle's plan still need (second listings, "Pazaryerinde Yok", the counts, the difference set, K9's proof).
// They go with the cycle's plan (FullStockReconcileHourly.DropSameRowsAsync), else with the read's rows (the retention).
public sealed class MarketplaceComparisonSamePage
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid RunId { get; set; }
    // How many results Entries holds (the read's "same" count is their sum).
    public int Count { get; set; }
    public required string Entries { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
