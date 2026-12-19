namespace MarketplaceHub.Application;

// ARC-012 (audit of 6 Dec 2026, roadmap O8): "why did this not go?" answered in one place. Whether an external write may go
// for a connection is decided by several switches in several layers (the server's flags, the connection's status,
// environment and master switch, its write policies, the full-reconcile schedule, the platform's verified capabilities, the
// order-read freshness at send time). WritePermission.Evaluate (Infrastructure) composes those existing checks for one
// connection, resource and trigger and names every gate that holds the write. Since ARC-012 F2-F4 (14-19 Dec 2026) every send
// path's gate lets a write through only when its own check AND WritePermission's stage both do (WriteGateDecision); tests prove
// the two agree on a matrix of states.

// What is written to the marketplace.
public enum WriteResource { Price, Stock, Publication, InvoiceLink, Shipment, Return }

// What starts the write. Price and stock: ChangeDispatch (a panel change queues the variant's dispatch), FollowUp (a poll's
// superseded answer queues the variant again), CatchUpScan ("Bekleyen Stok ve Fiyat Gönderimi", STOCK_RECONCILE_SHORT),
// HourlyReconcile and NightlyReconcile (the full stock and price check's hourly cycles and its deep run), ManualPanelSend
// ("Platformlarda Güncelle" on a product). Publication: "Yayınla". InvoiceLinkDelivery: the automatic delivery of an issued
// invoice's link. OrderAction: a shipment action or a return decision started from the panel.
public enum WriteTrigger { ChangeDispatch, FollowUp, CatchUpScan, HourlyReconcile, NightlyReconcile, ManualPanelSend, Publication, InvoiceLinkDelivery, OrderAction }

// Open: every gate passes now. CheckedAtSend: every stored gate passes, and a gate that depends on the moment of the send
// (the order read that must finish after the change, a previous send still on its way) is checked then; the screen says
// "Gönderim Anında Kontrol Edilir", never "Açık". Closed: at least one gate holds the write; every one is named.
public enum WritePermissionState { Open, CheckedAtSend, Closed }

public static class WritePermissionStates
{
    public const string Open = "OPEN";
    public const string CheckedAtSend = "CHECKED_AT_SEND";
    public const string Closed = "CLOSED";

    public static string Of(WritePermissionState state) => state switch
    {
        WritePermissionState.Open => Open,
        WritePermissionState.CheckedAtSend => CheckedAtSend,
        _ => Closed
    };
}

// A gate that holds the write (or one checked at send time): a stable code and a Turkish sentence for the owner.
public sealed record WritePermissionReason(string Code, string Message);

// One line of the connection's "Yazma Durumu": what is written and by what, whether it would go now and why not.
// DelaySeconds: the connection's write delay (STOCK_WRITE interval) an automatic send waits before it goes, 0 for none.
public sealed record WritePermissionLineView(
    string Key,
    string Label,
    string State,
    IReadOnlyList<WritePermissionReason> Reasons,
    IReadOnlyList<WritePermissionReason> SendTimeChecks,
    int DelaySeconds);

// The connection's write diagnosis, read-only. Note: what every line leaves to each item (an active offer, a link, a valid
// price, a ready invoice document), which no connection-level line can answer.
public sealed record WritePermissionView(Guid ConnectionId, string PlatformCode, DateTimeOffset EvaluatedAt, IReadOnlyList<WritePermissionLineView> Lines, string Note);

public interface IWritePermissionService
{
    // RESOURCE_NOT_FOUND (404) for a connection of another tenant, a deleted one or one that is not a marketplace.
    Task<ServiceResult<WritePermissionView>> DiagnoseAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken);
}
