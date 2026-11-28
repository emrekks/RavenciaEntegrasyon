using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Jobs;

// Queue phase 4, item 4 (28 Nov 2026): a marketplace write is not cancelled by a worker shutdown (Worker.FinishOnShutdown):
// cut off mid-request it could still be applied while the job records nothing. Its next request already stops before its
// quota token (KUYRUK-1), so a write between two requests goes back to the queue unsent. What remained was a request still in
// flight when the host's 40 s shutdown window closed: the process was killed, the lease ran on for up to two minutes, and the
// reaper then spent an attempt on it (LEASE_EXPIRED).
// Now, ShutdownHandoverAfter (25 s) after the shutdown began, a write job of the types below that is still running is marked
// for hand-over (JobLeaseService.MarkShutdownHandoverAsync): its heartbeat stops and its lease is cut to LeaseAfterMark, which
// still outlasts the process (the host stops waiting at 40 s, Docker kills at 45 s). Nothing is cancelled:
// - the job finishes in time: it records its real outcome under the same lease token, exactly as before;
// - the process ends first: the next worker's reaper re-queues it at once without spending an attempt (its attempt row stays,
//   with the code below) instead of LEASE_EXPIRED. Its ExternalEffect records stay as the killed run left them, so the next
//   run never re-sends blindly: an open record is read back or goes to review (ExternalEffectGuard), as after any kill.
// The lock group is untouched: the advisory lock lives on the killed process's own connection until the process is gone.
// Left as today (killed at the deadline, lease expiry recovers them): invoice writes (InvoiceSubmit, InvoiceCancellation and
// the deliveries, owner's invoice rules) and the capability and stage probes. Worker:Resilience:ShutdownHandover=false: off.
public static class ShutdownHandover
{
    public const string Code = "WORKER_SHUTDOWN_HANDOVER";
    public const string Summary = "Sunucu yeniden başlatılırken işlem yarıda kaldı; deneme hakkı harcanmadan sıraya geri alındı. Gönderilmiş olabilecek istek tekrar gönderilmeden önce okunarak doğrulanır.";

    public static readonly TimeSpan LeaseAfterMark = TimeSpan.FromSeconds(25);

    public static readonly IReadOnlyList<string> HandedOverJobTypes =
    [
        MarketplaceJobTypes.ShipmentAction, MarketplaceJobTypes.ReturnAction, MarketplaceJobTypes.CommonLabel,
        MarketplaceJobTypes.ProductCreate, MarketplaceJobTypes.ProductUpdate, MarketplaceJobTypes.ProductArchive,
        MarketplaceJobTypes.PriceInventorySync, MarketplaceJobTypes.StockProjectionDispatch
    ];

    public static bool Applies(string jobType) => HandedOverJobTypes.Contains(jobType, StringComparer.Ordinal);
}
