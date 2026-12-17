using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Jobs;

// Queue phase 4, item 4 (28 Nov 2026): a marketplace write is not cancelled by a worker shutdown (LeasedJobRunner.FinishOnShutdown):
// cut off mid-request it could still be applied while the job records nothing. Its next request already stops before its
// quota token (KUYRUK-1), so a write between two requests goes back to the queue unsent. What remained was a request still in
// flight when the host's 40 s shutdown window closed: the process was killed, the lease ran on for up to two minutes, and the
// reaper then spent an attempt on it (LEASE_EXPIRED).
// Now, ShutdownHandoverAfter (25 s) after the shutdown began, a write job of the allow-listed types below that is still running
// is marked for hand-over (JobLeaseService.MarkShutdownHandoverAsync): its heartbeat stops (the service refuses renewals once
// marked) and its lease is cut to LeaseAfterMark, which still outlasts the process (the host stops waiting at 40 s, Docker kills
// at 45 s). Nothing is cancelled:
// - the job finishes in time: it records its real outcome under the same lease token, exactly as before;
// - the process ends first: the next worker's reaper re-queues it at once without spending an attempt (its attempt row stays,
//   with the code below) instead of LEASE_EXPIRED, at most MaximumHandovers times per job; after that it spends an attempt as
//   before. Its ExternalEffect records stay as the killed run left them.
// Allow-list, not deny-list: only the types whose next run never re-sends a write that has a record. Each checks the record
// before sending: an open (unclear) one is read back or stops for review (ShipmentService: verifying; ActionJobService: review;
// LabelJobService, ProductUpdate/Archive and the Trendyol update groups: any record stops or skips the send). Left as today
// (killed at the deadline, lease expiry recovers them with an attempt spent):
// - PriceInventorySync and StockProjectionDispatch: a price/stock send re-opens its record and sends the values again on
//   purpose (PriceStockService), so a hand-over could re-send on a job's last attempt (owner rule: the automatic price/stock
//   sending is never broadened);
// - ProductCreate: a Shopify publish-only resend continues an open record;
// - invoice writes (InvoiceSubmit, InvoiceCancellation, the deliveries; owner's invoice rules) and the capability/stage probes.
// The lock group is untouched: the advisory lock lives on the killed process's own connection until the process is gone.
// Worker:Resilience:ShutdownHandover=false: off.
public static class ShutdownHandover
{
    public const string Code = "WORKER_SHUTDOWN_HANDOVER";
    public const string Summary = "Sunucu yeniden başlatılırken işlem yarıda kaldı; deneme hakkı harcanmadan sıraya geri alındı. Önceki istek kaydı olan bir yazma yeniden gönderilmez, okunarak doğrulanır ya da incelemeye düşer.";

    public static readonly TimeSpan LeaseAfterMark = TimeSpan.FromSeconds(25);

    // Hand-overs a job gets without spending an attempt; later ones spend one, as a plain expired lease.
    public const int MaximumHandovers = 3;

    public static readonly IReadOnlyList<string> HandedOverJobTypes =
    [
        MarketplaceJobTypes.ShipmentAction, MarketplaceJobTypes.ReturnAction, MarketplaceJobTypes.ReturnBulkAction, MarketplaceJobTypes.CommonLabel,
        MarketplaceJobTypes.ProductUpdate, MarketplaceJobTypes.ProductArchive
    ];

    public static bool Applies(string jobType) => HandedOverJobTypes.Contains(jobType, StringComparer.Ordinal);
}
