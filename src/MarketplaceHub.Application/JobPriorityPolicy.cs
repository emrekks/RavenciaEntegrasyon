namespace MarketplaceHub.Application;

/// <summary>
/// Single source of truth for integration job priorities (lower runs first).
/// The worker's hot lane takes priority 0..Worker:HotPriorityCeiling (default 2),
/// the background lane takes everything above it, the initial-data-sync lane takes -1
/// and the user lane takes BulkUserAction (-2) and below.
/// </summary>
public static class JobPriorityPolicy
{
    // Actions a user waits for (shipment and return actions, labels, a requested order refresh,
    // invoice submission and delivery) run in their own worker lane, ahead of everything else.
    public const int UserAction = -3;
    // Work in the same lane that nobody is waiting on one by one: a bulk invoice confirmation (150 invoices
    // become some 300 jobs) and the automatic steps that follow it. The lane leases lower numbers first, so
    // a single click waits at most for one running bulk job instead of behind the whole batch.
    public const int BulkUserAction = -2;
    public const int InitialDataSync = -1;
    public const int Realtime = 0;
    public const int Writes = 1;
    public const int Interactive = 2;
    public const int Default = 3;
    public const int Reconciliation = 4;
    public const int Catalog = 5;
    public const int Recovery = 6;

    /// <param name="userInitiated">
    /// True for jobs a user requested from the panel. A few recurring reads run in the hot lane
    /// when requested manually but stay in the background lane when the scheduler produces them.
    /// </param>
    public static bool IsUserAction(string jobType) => jobType is
        MarketplaceJobTypes.ShipmentAction or MarketplaceJobTypes.ReturnAction or MarketplaceJobTypes.ReturnBulkAction or MarketplaceJobTypes.CommonLabel or MarketplaceJobTypes.PriceInventorySync
        or MarketplaceJobTypes.OrderSync or MarketplaceJobTypes.ShopifyOrderSync or MarketplaceJobTypes.HepsiburadaOrderSync or MarketplaceJobTypes.N11OrderSync or MarketplaceJobTypes.PazaramaOrderSync or MarketplaceJobTypes.PttAvmOrderSync
        or InvoicingJobTypes.InvoiceSubmit or InvoicingJobTypes.MarketplaceDelivery or InvoicingJobTypes.ManualOrderInvoiceDelivery;

    // Priority of a job a user requested from the panel.
    public static int ForUser(string jobType) => IsUserAction(jobType) ? UserAction : For(jobType, userInitiated: true);

    // A user-lane job requested in bulk (or produced automatically) runs after the single requests.
    public static int ForUserLane(bool bulk) => bulk ? BulkUserAction : UserAction;

    // An automatic follow-up (status check, document, delivery) keeps the pace of the job that started the
    // chain: a single user's invoice stays a single request, a bulk one or an unknown start stays bulk.
    public static int ForFollowUp(int? triggeringPriority) =>
        triggeringPriority is { } priority && priority <= UserAction ? UserAction : BulkUserAction;

    // A store's automatic price and stock sends run one at a time, in three tiers: a sale's decrease, then any other decrease
    // (a stock file, a marketplace's lower stock taken over, a manual decrease, a lower count), then price edits and increases
    // (owner, 16 Dec 2026: 1,344 price edits kept a sale's stock from Pazarama for over an hour, and the last unit could be
    // sold twice meanwhile; 17 Dec 2026: a sale goes ahead of a stock file's decreases too). The tier sets only when a send
    // goes, never what it carries; the dispatch of a change and the send it makes share it. All three stay in the hot range.
    // Price edits and increases (2) share their priority with the automatic return actions of the same lane, taken by age; a
    // product's content (create, update) waits behind them at 3, and a price send that waited PriceSendAging is leased as
    // another decrease (LeaseRank), so a steady stream of decreases cannot hold it back for ever.
    public static int ForStockSend(StockSendTier tier) => tier switch
    {
        StockSendTier.Sale => Realtime,
        StockSendTier.Decrease => Writes,
        _ => Interactive
    };

    // How long a price edit or an increase waits, from the moment it could run, before it is leased as another decrease.
    public static readonly TimeSpan PriceSendAging = TimeSpan.FromMinutes(15);

    public static readonly IReadOnlyList<string> AgingStockSendJobTypes = [MarketplaceJobTypes.StockProjectionDispatch, MarketplaceJobTypes.PriceInventorySync];

    // A product's content (create, update, at 3) waits only behind the price and stock sends of its own store: while none of
    // them is a candidate of the lease, JobLeaseService ranks it 2, so one store's price backlog never holds another store's
    // product writes (17 Dec 2026). A price send of the store that is running (its lock group busy) hides the ones queued
    // behind it from the candidates; the product then takes a free slot beside it, which delays none of that store's prices.
    public static readonly IReadOnlyList<string> ProductContentJobTypes = [MarketplaceJobTypes.ProductCreate, MarketplaceJobTypes.ProductUpdate];

    // The rank a queued job is leased by (JobLeaseService orders the candidates by it; the SQL there says the same). Only a price
    // edit's or an increase's dispatch or send that has waited PriceSendAging ranks as another decrease; its stored priority,
    // and so its tier, stays.
    public static int LeaseRank(string jobType, int priority, DateTimeOffset runnableSince, DateTimeOffset now) =>
        priority == ForStockSend(StockSendTier.PriceOrIncrease) && AgingStockSendJobTypes.Contains(jobType) && runnableSince <= now - PriceSendAging
            ? ForStockSend(StockSendTier.Decrease)
            : priority;

    // The tier a queued dispatch or send stands for. Any other priority (an owner's send at -3) is no decrease of its own.
    public static StockSendTier StockSendTierOf(int priority) => priority switch
    {
        Realtime => StockSendTier.Sale,
        Writes => StockSendTier.Decrease,
        _ => StockSendTier.PriceOrIncrease
    };

    // A read's priority, scheduled or started by its refresh button. Another workspace's question read is short work (the "acil"
    // lane): its package leaves one place for its long jobs, and behind a brand list read for an hour its customers' questions
    // waited that hour (30 Dec 2026). The installation's own has no such limit, so its question reads stay with the background
    // reads and never go before a return.
    public static int ForRead(string jobType, bool otherWorkspace, bool userInitiated = false) =>
        otherWorkspace && jobType == MarketplaceJobTypes.QuestionSync ? Interactive : For(jobType, userInitiated);

    public static int For(string jobType, bool userInitiated) => jobType switch
    {
        // A background sweep (deadlines, adjustments, delivery recovery): it must not share the first-import slot
        // that user-waited invoice work also depends on.
        InvoicingJobTypes.InvoiceDueScan => Reconciliation,

        MarketplaceJobTypes.OrderSync or MarketplaceJobTypes.ShopifyOrderSync or MarketplaceJobTypes.HepsiburadaOrderSync or MarketplaceJobTypes.N11OrderSync or MarketplaceJobTypes.PazaramaOrderSync or MarketplaceJobTypes.PttAvmOrderSync
            or MarketplaceJobTypes.OrderStatusSync or MarketplaceJobTypes.ShopifyOrderStatusSync or MarketplaceJobTypes.HepsiburadaOrderStatusSync or MarketplaceJobTypes.PazaramaOrderStatusSync or MarketplaceJobTypes.PttAvmOrderStatusSync
            or MarketplaceJobTypes.ShipmentAction or MarketplaceJobTypes.CommonLabel
            or MarketplaceJobTypes.WebhookIngest or MarketplaceJobTypes.ShopifyWebhookIngest or MarketplaceJobTypes.HepsiburadaWebhookIngest => Realtime,

        // A price edit or an increase; a decrease is queued ahead of it (ForStockSend).
        MarketplaceJobTypes.StockProjectionDispatch or MarketplaceJobTypes.PriceInventorySync => ForStockSend(StockSendTier.PriceOrIncrease),

        // A product's content (create, update) goes behind every price and stock send of its store (owner, 17 Dec 2026). The
        // "yazma" lane takes it by its type, so the priority above the hot ceiling changes only its order there; a write is
        // never held for its quota nor spread at startup.
        MarketplaceJobTypes.ProductCreate or MarketplaceJobTypes.ProductUpdate => Default,

        MarketplaceJobTypes.ReturnSync or MarketplaceJobTypes.ReturnStatusSync or MarketplaceJobTypes.ReturnAction or MarketplaceJobTypes.ReturnBulkAction => Interactive,

        MarketplaceJobTypes.HepsiburadaOrderRecoverySync or MarketplaceJobTypes.N11OrderRecoverySync or MarketplaceJobTypes.PazaramaOrderRecoverySync or MarketplaceJobTypes.PttAvmOrderRecoverySync or MarketplaceJobTypes.HepsiburadaReturnSync =>
            userInitiated
            ? Interactive : Default,

        MarketplaceJobTypes.OrderReconciliation or MarketplaceJobTypes.ShopifyOrderReconciliation
            or MarketplaceJobTypes.ReturnReconciliation or MarketplaceJobTypes.StockReconciliation
            or MarketplaceJobTypes.ProductArchive or MarketplaceJobTypes.ProductApprovalReconcile
            or MarketplaceJobTypes.TrendyolFinanceSync or MarketplaceJobTypes.PazaramaFinanceSync or MarketplaceJobTypes.N11SettlementSync or MarketplaceJobTypes.HepsiburadaFinanceSync => Reconciliation,

        MarketplaceJobTypes.ProductSync or MarketplaceJobTypes.ShopifyProductSync or MarketplaceJobTypes.HepsiburadaProductSync
            or MarketplaceJobTypes.ReferenceSync or MarketplaceJobTypes.HepsiburadaReferenceSync or MarketplaceJobTypes.N11ReferenceSync or MarketplaceJobTypes.PazaramaReferenceSync or MarketplaceJobTypes.PttAvmReferenceSync
            or MarketplaceJobTypes.CatalogStructureImport => Catalog,

        // Link verification runs after the user's imports in the product-catalog lane.
        MarketplaceJobTypes.OrderRecoverySync or MarketplaceJobTypes.ShopifyOrderRecoverySync
            or MarketplaceJobTypes.ListingVerify or MarketplaceJobTypes.ListingLookup => Recovery,

        // The marketplace comparison the owner starts: a long whole-catalog read in the product-catalog lane (Katalog), after
        // every read a user waits for and the new orders.
        MarketplaceJobTypes.MarketplaceComparison => Recovery,

        // The picture archive and its verification: background copies nobody waits for, after every read in the
        // product-catalog lane.
        ProductMediaJobTypes.Archive or ProductMediaJobTypes.Verify => Recovery,

        _ => Default
    };
}

// The place of an automatic price and stock send in its store's queue, first to last (JobPriorityPolicy.ForStockSend).
public enum StockSendTier
{
    Sale,
    Decrease,
    PriceOrIncrease
}
