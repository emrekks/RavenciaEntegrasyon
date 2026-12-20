using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

// The top bar's Çalışanlar beside the background runs (owner, 19 Dec 2026: MZ048's Trendyol update waited for Trendyol's
// batch result while the popover said "Çalışan İşlem Yok"): the marketplace sends a person started from the panel that have
// not ended. A person's send is a job of one of JobTypes whose TriggerType is "user": every panel send site sets it (a
// product's publication, its update or picture send, a "Stok ve Fiyatı Gönder", a "Satışa Aç / Kapat"), while the automatic
// sends (an order's stock, the nightly run, a price edit's event send) are "scheduled" and never listed, except the one a
// browser was answered with (StartedJobIds): a price/stock send whose values an automatic job already waits to send gets that
// job back (JobDedupPolicy.ReuseHeldElseRetire), which stays "scheduled" and is listed for the browser that asked. A job names no
// user, so the list is the tenant's, like the background runs. The bulk return decision is a background run of its own
// (RETURN_* jobs, not among JobTypes), so no work shows twice. A job leaves the list when it ends; its result is the notice
// the screen that started it writes, or the server's when no browser told it (RunningSendNoticePolicy).
public static class RunningSendPolicy
{
    public const string UserTrigger = "user";
    public static readonly IReadOnlyList<string> JobTypes =
        [MarketplaceJobTypes.ProductCreate, MarketplaceJobTypes.ProductUpdate, MarketplaceJobTypes.ProductArchive, MarketplaceJobTypes.PriceInventorySync];
    // Not ended yet: queued, running, or waiting for its next check. A job stopped for the owner (BLOCKED, MANUAL_REVIEW)
    // has ended as far as he is concerned: the job alerts tell him.
    public static readonly IReadOnlyList<JobStatus> OpenStatuses = [JobStatus.Pending, JobStatus.Leased, JobStatus.RetryScheduled];
    // The jobs read (newest first) and the rows listed: one send of many products is one row a store.
    public const int MaximumJobs = 300;
    public const int MaximumListed = 20;
    // The jobs a browser was answered with and still follows (web: shared/started-sends.ts), at most this many a read.
    public const int MaximumStartedJobIds = 50;

    // The "jobIds" of GET /notifications/running-sends: a comma list; what is no job id is left out, each once.
    public static IReadOnlyList<Guid> StartedJobIds(string? text) =>
        [.. (text ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => Guid.TryParse(value, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).Distinct().Take(MaximumStartedJobIds)];

    // What the send does (the panel's words: RunningWorkList).
    public const string Publish = "PUBLISH";
    public const string Update = "UPDATE";
    public const string Pictures = "PICTURES";
    public const string PriceStock = "PRICE_STOCK";
    public const string Price = "PRICE";
    public const string Stock = "STOCK";
    public const string SaleOpen = "SALE_OPEN";
    public const string SaleClose = "SALE_CLOSE";

    // Where it stands.
    public const string Queued = "QUEUED";
    public const string Sending = "SENDING";
    public const string AwaitingResult = "AWAITING_RESULT";
    public const string AwaitingApproval = "AWAITING_APPROVAL";
    public const string Retrying = "RETRYING";

    // A Shopify "Platformlarda Güncelle" is its publication marked update-only (a PRODUCT_CREATE job); a product update that
    // carried the pictures alone is a picture send.
    public static string Operation(string jobType, bool updateOnly, IReadOnlyCollection<string>? fields, bool close, bool holdPrice, bool holdStock) => jobType switch
    {
        MarketplaceJobTypes.ProductCreate => updateOnly ? Update : Publish,
        MarketplaceJobTypes.ProductUpdate => fields is { Count: 1 } && fields.Contains(ProductUpdateFields.Images) ? Pictures : Update,
        MarketplaceJobTypes.ProductArchive => close ? SaleClose : SaleOpen,
        _ => holdPrice ? Stock : holdStock ? Price : PriceStock
    };

    // A waiting check (JobWaitingPolicy) waits for the marketplace's answer, or for its approval; a card of a grouped send
    // waiting for the group, or behind another write of the card, is still queued; the next phase of an update goes at once.
    public static string State(JobStatus status, string? lastErrorCode)
    {
        if (status == JobStatus.Leased) return Sending;
        if (status != JobStatus.RetryScheduled) return Queued;
        return lastErrorCode switch
        {
            "PRODUCT_UPDATE_NEXT_PHASE" => Sending,
            "PRODUCT_UPDATE_GROUP_PENDING" or "PRODUCT_WRITE_IN_PROGRESS" => Queued,
            JobWaitingPolicy.ApprovalPendingCode or "HEPSIBURADA_PRODUCT_APPROVAL_PENDING" => AwaitingApproval,
            _ when JobWaitingPolicy.IsWaitingCode(lastErrorCode) => AwaitingResult,
            _ => Retrying
        };
    }

    // The row of several jobs (a model's colour cards, a bulk send's products) says the furthest any of them got.
    private static readonly string[] Rank = [Sending, AwaitingResult, AwaitingApproval, Retrying, Queued];
    public static string RowState(IEnumerable<string> states)
    {
        var set = states.ToHashSet(StringComparer.Ordinal);
        return Rank.FirstOrDefault(set.Contains) ?? Queued;
    }

    // The picked fields a product update job keeps (ProductUpdateJobPayload.Fields): upper-cased, each once, in order, without
    // the retired ORIGIN the update drops too (ProductUpdateFields.Sections); null when the update sends every field it can.
    public static IReadOnlyList<string>? NormalizedFields(IReadOnlyCollection<string>? fields) =>
        fields is null ? null : [.. fields.Select(field => field?.Trim().ToUpperInvariant() ?? "").Where(field => field.Length > 0 && field != "ORIGIN").Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
}

// One row of Çalışanlar's sends: one store's jobs of one send (their correlation id) doing one thing. Subject is the product's
// model code (its name when it has none) when the send is about one product (Products = 1), and ProductId the card to open
// then; a send of several products names their count only. StartedAt is its first job's.
public sealed record RunningSendView(string Key, string PlatformCode, string Operation, string State, string? Subject, int Products, Guid? ProductId, DateTimeOffset StartedAt);
