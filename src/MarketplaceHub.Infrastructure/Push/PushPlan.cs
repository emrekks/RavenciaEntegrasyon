using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Push;

// A phone that may be told, with what decides which notices it gets.
internal sealed record PushRecipient(Guid DeviceId, Guid UserId, string DeviceToken, string Environment, DateTimeOffset CreatedAt, DateTimeOffset LastSeenAt, MembershipRole Role, string Workspace,
    IReadOnlyDictionary<string, bool> Switches, bool PlatformAdministrator = false)
{
    // The bell shows the notices of unreadable orders to these roles only (PanelNotificationService.NewOrdersAsync).
    public bool Elevated => Role is MembershipRole.Owner or MembershipRole.Administrator;

    public bool Wants(string kind, Guid? noticeUserId) =>
        (noticeUserId is null || noticeUserId == UserId)
        && PushKinds.All.FirstOrDefault(entry => entry.Code == kind) is { } known
        && known.IsFor(Elevated, PlatformAdministrator)
        && Switches.GetValueOrDefault(kind, known.DefaultOn);
}

internal sealed record PushNotice(Guid Id, string Kind, Guid? UserId, string? PlatformCode, string? StoreName, string? Href, PushCount Count, DateTimeOffset CreatedAt, bool ResultUnknown = false, string? Words = null);

internal sealed record PlannedPush(Guid NotificationId, string Kind, string Body, string Href);

// Which pushes one phone gets for the notices of one pass. A burst rings once: more than three notices of one kind and store are told
// as one with their total, and what is left over ten pushes as one more. The Admin Paneli's are grouped by what they say, not by firm:
// one outage stops the orders of many.
internal static class PushPlan
{
    internal const int SameKindLimit = 3;
    internal const int DeviceLimit = 10;
    internal const string ManyHref = "/jobs?sekme=bildirimler";

    internal static IReadOnlyList<PlannedPush> For(PushRecipient recipient, IEnumerable<PushNotice> notices)
    {
        var planned = new List<(PlannedPush Push, DateTimeOffset At, int Notices)>();
        foreach (var group in notices.Where(notice => notice.CreatedAt > recipient.CreatedAt && recipient.Wants(notice.Kind, notice.UserId))
            .GroupBy(notice => notice.Kind == PushKinds.PlatformAlerts ? (notice.Kind, null, notice.Words) : (notice.Kind, notice.PlatformCode, notice.StoreName)))
        {
            var rows = group.OrderByDescending(notice => notice.CreatedAt).ThenByDescending(notice => notice.Id).ToList();
            if (rows.Count > SameKindLimit)
            {
                var told = group.Key.Kind == PushKinds.PlatformAlerts && rows[0].Words is { } words ? rows[0] with { Words = AdminNoticePolicy.PhoneWords(words, rows.Count) } : rows[0];
                var push = One(recipient.Workspace, told, Total(group.Key.Kind, rows), ListHref(group.Key.Kind), rows.All(row => row.ResultUnknown));
                planned.Add((push, rows[0].CreatedAt, rows.Count));
            }
            else planned.AddRange(rows.Select(row => (Single(row), row.CreatedAt, 1)));
        }
        PlannedPush Single(PushNotice row) => One(recipient.Workspace, row, row.Kind == PushKinds.InvoiceErrors ? PushCount.Unknown : row.Count,
            PanelNotificationPolicy.InternalHref(row.Href) ?? ListHref(row.Kind), row.ResultUnknown);
        // The Admin Paneli's go first: they are few, and the leftover push leads to the own panel's list.
        var ordered = planned.OrderByDescending(entry => entry.Push.Kind == PushKinds.PlatformAlerts).ThenByDescending(entry => entry.At).ThenByDescending(entry => entry.Push.NotificationId).ToList();
        if (ordered.Count <= DeviceLimit) return [.. ordered.Select(entry => entry.Push)];
        var rest = ordered.Skip(DeviceLimit).ToList();
        return [.. ordered.Take(DeviceLimit).Select(entry => entry.Push), rest[0].Push with { Body = PushText.ManyBody(recipient.Workspace, rest.Sum(entry => entry.Notices)), Href = ManyHref }];
    }

    // Invoice errors are counted by notice, without the unknown results among them; the other kinds by the records their cards list.
    private static PushCount Total(string kind, List<PushNotice> rows) =>
        kind == PushKinds.InvoiceErrors ? new(rows.Count(row => !row.ResultUnknown)) : PushCount.Sum([.. rows.Select(row => row.Count)]);

    // resultUnknown: every notice told here is a "Fatura Sonucu Belirsiz", which is not known to be an error.
    private static PlannedPush One(string workspace, PushNotice notice, PushCount count, string href, bool resultUnknown) =>
        new(notice.Id, notice.Kind, notice.Words is { } words ? PushText.PanelBody(notice.Kind == PushKinds.PlatformAlerts ? AdminNoticePolicy.PanelName : workspace, words)
            : PushText.Body(notice.Kind, notice.PlatformCode, notice.StoreName, workspace, count, resultUnknown), href);

    // The page that lists a kind's records.
    private static string ListHref(string kind) => kind switch
    {
        PushKinds.NewOrders => NewOrderNoticePolicy.NewTabHref,
        PushKinds.CancelledOrders => CancelledOrderNoticePolicy.CancelledTabHref,
        PushKinds.InvoiceErrors => "/invoices",
        PushKinds.OrderQuarantine => OrderQuarantinePolicy.Href,
        PushKinds.PlatformAlerts => AdminNoticePolicy.Href,
        _ => JobFailureAlertPolicy.SummaryHref
    };
}
