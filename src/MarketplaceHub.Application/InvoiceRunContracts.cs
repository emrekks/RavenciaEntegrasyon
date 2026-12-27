using System.Globalization;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

// "Faturalar kestirirken arka plan işlemlerine düşmüyor, tamamlanınca da bilgilere düşmesi lazım" (owner, 27 Dec 2026): an
// invoice the owner confirmed or sent again is a background run (BackgroundRun) with one item per invoice, from his press until
// the chain ends (provider, document, marketplace). The run follows; it never issues, sends or retries anything, and nothing
// waits for it. An item's outcome is read from the invoice as it is stored, never from one job's answer, so it is the same
// whoever finished the invoice: the request, a worker or a retry hours later.
public enum InvoiceRunState
{
    // Still going: the row's step.
    Issuing,
    AwaitingProvider,
    Delivering,
    // Ended.
    Delivered,
    IssuedNotDelivered,
    NotIssued,
    // The owner's own step set the record aside (a new draft, a cancelled record).
    Withdrawn,
    ResultUnknown,
    // Ended by the run's own limits, not by the invoice: nothing moved any more (Unsettled: whether it was issued is not known).
    Unsettled,
    IssuedUnsettled
}

/// <summary>An invoice the owner sent on its way: the job his press queued, and whether the invoice was issued before (only its delivery runs).</summary>
public sealed record InvoiceRunStart(Guid InvoiceId, Guid JobId, bool DeliveryOnly);

public interface IInvoiceRunService
{
    /// <summary>Notes the invoices as one run and returns its id; null when none is new (a repeated press) or it could not be written. Never throws.</summary>
    Task<Guid?> StartAsync(Guid tenantId, Guid userId, IReadOnlyList<InvoiceRunStart> invoices);

    /// <summary>
    /// The request that issued the invoices closes what has ended and, with the last one, the run with its one notice; its answer tells
    /// the refusals on screen. Never throws; the sweep does the same every two minutes.
    /// </summary>
    Task SettleAsync(Guid tenantId, Guid runId);

    /// <summary>The same for the open run of one invoice, right after a job of it ran.</summary>
    Task SettleInvoiceAsync(Guid tenantId, string jobPayloadJson);
}

public static class InvoiceRunPolicy
{
    public const string SubjectType = "INVOICE";
    public const string Issue = "INVOICE_ISSUE";
    public const string Delivery = "INVOICE_DELIVERY";
    public static readonly IReadOnlyList<string> Kinds = [Issue, Delivery];

    // A run never stays open for ever. The automatic delivery attempts span about 55 hours (InvoiceDeliveryAutoRetryPolicy); after
    // MaximumAge the item closes with what is known. An invoice not issued yet whose jobs all stopped closes sooner.
    public static readonly TimeSpan MaximumAge = TimeSpan.FromDays(3);
    public static readonly TimeSpan QuietBeforeIssue = TimeSpan.FromHours(2);

    public static bool IsKind(string kind) => kind is Issue or Delivery;

    public static bool HasEnded(InvoiceRunState state) => state > InvoiceRunState.Delivering;

    /// <param name="deliveryOnly">How many of the invoices were issued before: only their delivery runs.</param>
    public static string Title(int count, int deliveryOnly) =>
        $"{(count > 1 ? $"{count} " : "")}Fatura {(deliveryOnly == 0 ? "Kesiliyor" : deliveryOnly == count ? "İletiliyor" : "İşleniyor")}";

    /// <summary>
    /// Where the invoice stands. status null: the record is gone. problem: the panel's one problem state (InvoiceProblemNoticePolicy);
    /// it ends the item only while no job of the invoice waits or runs (openJob), because a resend starts from a problem state.
    /// </summary>
    public static InvoiceRunState Read(InvoiceStatus? status, string? lastErrorCode, InvoiceProblemNoticePolicy.State? problem, bool openJob,
        DateTimeOffset startedAt, DateTimeOffset changedAt, DateTimeOffset now)
    {
        switch (status)
        {
            case null: return InvoiceRunState.ResultUnknown;
            case InvoiceStatus.Completed: return InvoiceRunState.Delivered;
            case InvoiceStatus.CancellationPending or InvoiceStatus.Cancelled or InvoiceStatus.CancellationRejected: return InvoiceRunState.IssuedNotDelivered;
            case InvoiceStatus.CancelledLocal: return InvoiceRunState.Withdrawn;
        }
        if (!openJob && problem is { } stopped)
            return stopped switch
            {
                InvoiceProblemNoticePolicy.State.ResultUnknown => InvoiceRunState.ResultUnknown,
                // A commercial invoice the buyer rejected was issued.
                InvoiceProblemNoticePolicy.State.CreationRefused when !InvoiceProblemNoticePolicy.IsBuyerRejected(status.Value, lastErrorCode) => InvoiceRunState.NotIssued,
                _ => InvoiceRunState.IssuedNotDelivered
            };
        // In review without a problem state: the owner said the provider holds none, and nothing is sent until he presses again.
        if (!openJob && status == InvoiceStatus.ManualReview) return InvoiceRunState.NotIssued;
        var issued = status is InvoiceStatus.Accepted or InvoiceStatus.MarketplacePending or InvoiceStatus.MarketplaceFailed or InvoiceStatus.AdjustmentRequired;
        var lastMove = changedAt > startedAt ? changedAt : startedAt;
        if (now - startedAt >= MaximumAge || !issued && !openJob && now - lastMove >= QuietBeforeIssue)
            return issued ? InvoiceRunState.IssuedUnsettled : InvoiceRunState.Unsettled;
        return issued ? InvoiceRunState.Delivering
            : status is InvoiceStatus.Submitted or InvoiceStatus.UnknownResult ? InvoiceRunState.AwaitingProvider : InvoiceRunState.Issuing;
    }

    /// <summary>The step code of a running invoice for the Çalışanlar row; null once it ended.</summary>
    public static string? StepCode(InvoiceRunState state) => state switch
    {
        InvoiceRunState.Issuing => "ISSUING",
        InvoiceRunState.AwaitingProvider => "AWAITING_PROVIDER",
        InvoiceRunState.Delivering => "DELIVERING",
        _ => null
    };

    public static string ItemStatus(InvoiceRunState state) => state switch
    {
        InvoiceRunState.Delivered => BackgroundRunItemStatuses.Succeeded,
        InvoiceRunState.IssuedNotDelivered or InvoiceRunState.NotIssued or InvoiceRunState.Withdrawn => BackgroundRunItemStatuses.Failed,
        _ => BackgroundRunItemStatuses.Unknown
    };

    /// <summary>What the opened row says of an ended invoice; the reason itself is the invoice problem notice's and the Faturalar row's.</summary>
    public static string? ItemMessage(InvoiceRunState state) => state switch
    {
        InvoiceRunState.IssuedNotDelivered => "Fatura kesildi ama pazaryerine iletimi tamamlanmadı.",
        InvoiceRunState.NotIssued => "Fatura kesilmedi.",
        InvoiceRunState.Withdrawn => "Fatura kaydı iptal edildi.",
        InvoiceRunState.ResultUnknown or InvoiceRunState.Unsettled => "Faturanın sonucu bilinmiyor.",
        InvoiceRunState.IssuedUnsettled => "Fatura kesildi; pazaryerine iletildiği doğrulanamadı.",
        _ => null
    };
}

/// <summary>The one end notice of an invoice run ("background-run:{id}").</summary>
public static class InvoiceRunNoticeText
{
    /// <param name="DeliveryOnly">The invoice was issued before the run: the run only delivered it, and never says that it issued it.</param>
    public sealed record Item(string OrderNumber, string PlatformName, InvoiceRunState State, bool DeliveryOnly = false);

    public sealed record Notice(string Severity, string Title, string Message);

    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    /// <summary>
    /// Null when he has it already. problemTold: an invoice problem notice of this invoice was raised or closed since the run began
    /// (InvoiceProblemNotices), which says the same end with its reason. stopTold: a job of the invoice stopped since then and the bell
    /// said so (JobFailureAlertPolicy); an end that knows no more than that is not told again. answered: the run is ended by the
    /// request he waits for, whose answer names a refusal.
    /// </summary>
    public static Notice? ForOne(Item item, bool problemTold, bool stopTold = false, bool answered = false)
    {
        if (problemTold || item.State == InvoiceRunState.Withdrawn || answered && item.State == InvoiceRunState.NotIssued
            || stopTold && item.State is not (InvoiceRunState.Delivered or InvoiceRunState.NotIssued)) return null;
        var deliveryOnly = item.DeliveryOnly;
        var to = NoticeTurkish.Dative(item.PlatformName);
        return item.State switch
        {
            InvoiceRunState.Delivered when deliveryOnly => new(PanelNotificationSeverities.Success, "Fatura İletildi", $"Fatura {to} iletildi."),
            InvoiceRunState.Delivered => new(PanelNotificationSeverities.Success, "Fatura Kesildi", $"Fatura kesildi ve {to} iletildi."),
            InvoiceRunState.IssuedNotDelivered => new(PanelNotificationSeverities.Warning, deliveryOnly ? "Fatura İletilemedi" : "Fatura Kesildi, İletilemedi",
                $"{(deliveryOnly ? "Fatura" : "Fatura kesildi ama")} {to} iletilemedi; nedeni Faturalar sayfasında."),
            InvoiceRunState.NotIssued => new(PanelNotificationSeverities.Error, "Fatura Kesilemedi", "Fatura kesilmedi; nedeni Faturalar sayfasında."),
            InvoiceRunState.IssuedUnsettled => new(PanelNotificationSeverities.Warning, "Fatura İletimi Sonuçlanmadı",
                $"Fatura {(deliveryOnly ? "daha önce kesildi" : "kesildi")}; {to} iletildiği doğrulanamadı. Faturalar sayfasında inceleyin."),
            _ => new(PanelNotificationSeverities.Warning, "Fatura Sonucu Bilinmiyor", "Fatura işlemi sonuçlanmadı; kesilip kesilmediği bilinmiyor. Faturalar sayfasında inceleyin.")
        };
    }

    /// <summary>A bulk run always ends with its counts; which invoice stopped and why stays with the problem notices.</summary>
    public static Notice ForMany(IReadOnlyList<Item> items)
    {
        // The ones the run issued and the ones it only delivered are counted apart: an invoice of last week was not "kesildi" now.
        var before = items.Count(item => item.DeliveryOnly);
        var (onlyIssued, onlyDelivered) = (before == 0, before == items.Count);
        string Named(int count, bool deliveryOnly) => $"{count.ToString(Turkish)} {(deliveryOnly && !onlyDelivered ? "önceden kesilmiş fatura" : "fatura")}";
        string? Group(bool? deliveryOnly, string text, params InvoiceRunState[] states)
        {
            var group = items.Where(item => (deliveryOnly is null || item.DeliveryOnly == deliveryOnly) && states.Contains(item.State)).ToList();
            var platforms = group.Select(item => item.PlatformName).Distinct(StringComparer.Ordinal).ToList();
            return group.Count == 0 ? null : $"{Named(group.Count, deliveryOnly == true)} {text.Replace("{to}", platforms.Count == 1 ? NoticeTurkish.Dative(platforms[0]) : "pazaryerlerine", StringComparison.Ordinal)}";
        }
        string?[] groups =
        [
            Group(false, "kesildi ve {to} iletildi", InvoiceRunState.Delivered),
            Group(true, "{to} iletildi", InvoiceRunState.Delivered),
            Group(false, "kesildi ama iletilemedi", InvoiceRunState.IssuedNotDelivered),
            Group(true, "iletilemedi", InvoiceRunState.IssuedNotDelivered),
            Group(false, "kesildi ama iletildiği doğrulanamadı", InvoiceRunState.IssuedUnsettled),
            Group(true, "için iletim doğrulanamadı", InvoiceRunState.IssuedUnsettled),
            Group(null, "kesilmedi", InvoiceRunState.NotIssued, InvoiceRunState.Withdrawn),
            Group(null, "için sonuç bilinmiyor", InvoiceRunState.ResultUnknown, InvoiceRunState.Unsettled)
        ];
        var delivered = items.Count(item => item.State == InvoiceRunState.Delivered);
        var message = string.Join(", ", groups.OfType<string>()) + (delivered == items.Count ? "." : "; nedenleri Faturalar sayfasında.");
        if (delivered == items.Count)
            return new(PanelNotificationSeverities.Success, onlyIssued || onlyDelivered ? $"{items.Count} Fatura {(onlyIssued ? "Kesildi" : "İletildi")}" : $"{items.Count - before} Fatura Kesildi, {before} Fatura İletildi", message);
        var (part, whole) = onlyIssued ? ("Kesildi", "Kesimi") : onlyDelivered ? ("İletildi", "İletimi") : ("Tamamlandı", "İşlemi");
        return new(PanelNotificationSeverities.Warning, delivered > 0 ? $"Faturaların Bir Kısmı {part}" : $"Toplu Fatura {whole} Tamamlanamadı", message);
    }
}
