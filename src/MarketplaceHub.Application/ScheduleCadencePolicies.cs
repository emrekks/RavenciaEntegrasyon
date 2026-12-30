using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

public enum EffectVerdict { Applied, NotApplied, Unknown }
public enum ExternalEffectOutcome { Applied, NotApplied, Unresolved, Wait }

// How an unclear marketplace action is settled by reading the marketplace. "Not applied" is
// trusted only two minutes after the request (marketplaces apply some actions asynchronously);
// an action the marketplace cannot confirm within 30 minutes is closed as unresolved.
public static class ExternalEffectReconcilePolicy
{
    // A closed record's outcome: APPLIED when a read confirmed it, UNRESOLVED when it was closed without any
    // read telling (Q-2: that is not "applied"). A record closed by a successful send carries none.
    public const string AppliedOutcome = "APPLIED";
    public const string UnresolvedOutcome = "UNRESOLVED";
    // A product publish whose own answer was unclear, closed because a later publish of the same product on the same
    // connection succeeded (PublicationJobSupersession): not a read of this request's effect, but nothing is left to check.
    public const string SupersededOutcome = "SUPERSEDED";

    public static readonly TimeSpan MinimumAgeForNotApplied = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan UnresolvedAfter = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(15);
    // Records written before effects carried their context cannot be checked; they are closed after a week.
    public static readonly TimeSpan LegacyCloseAfter = TimeSpan.FromDays(7);

    // An unclear outcome is closed as unresolved only after several unclear reads spread over at least
    // UnresolvedAfter of verification actually done: a time the worker was stopped (a deploy, a restart, an outage)
    // between two reads does not count, so the first unclear read after it does not close an older action.
    public const int MinimumUnclearChecks = 5;
    // A longer pause between two reads means the worker (or the job) was not running; it is not counted.
    public static readonly TimeSpan MaximumCountedCheckGap = TimeSpan.FromMinutes(5);
    // A wall-clock cap: when the reads keep arriving more than MaximumCountedCheckGap apart (a congested queue),
    // the counted time never grows; a day after the action, the unclear reads alone close it as unresolved.
    public static readonly TimeSpan UnresolvedAfterAge = TimeSpan.FromHours(24);

    public static ExternalEffectOutcome Decide(EffectVerdict verdict, TimeSpan age, int unclearChecks, TimeSpan verificationTime) => verdict switch
    {
        EffectVerdict.Applied => ExternalEffectOutcome.Applied,
        EffectVerdict.NotApplied when age >= MinimumAgeForNotApplied => ExternalEffectOutcome.NotApplied,
        EffectVerdict.Unknown when unclearChecks >= MinimumUnclearChecks && (verificationTime >= UnresolvedAfter || age >= UnresolvedAfterAge) => ExternalEffectOutcome.Unresolved,
        _ => ExternalEffectOutcome.Wait
    };

    // Counts one more unclear read and adds the time since the previous read, unless that gap was too long.
    public static (int UnclearChecks, int VerificationSeconds) RecordUnclearCheck(int unclearChecks, int verificationSeconds, DateTimeOffset? lastCheckedAt, DateTimeOffset now)
    {
        var gap = lastCheckedAt is { } last && now > last ? now - last : TimeSpan.Zero;
        var counted = gap <= MaximumCountedCheckGap ? (int)gap.TotalSeconds : 0;
        return (Math.Max(0, unclearChecks) + 1, Math.Max(0, verificationSeconds) + counted);
    }

    public static string JobDedupKey(Guid effectId) => $"effect-reconcile:{effectId:N}";

    // The read-back of an unclear return decision writes the return claim, which the return reads write too,
    // so it runs under their lock group; package and order checks run with the order reads. The group is
    // stored on the job, so the lease query and the quota backoff check the same group the lock takes.
    public static string LockGroup(string? action) => action is "RETURN_APPROVE" or "RETURN_REJECT" ? "returns" : "orders";

    public static IntegrationJob NewJob(ExternalEffectRecord effect, DateTimeOffset now, DateTimeOffset availableAt)
    {
        var payload = System.Text.Json.JsonSerializer.Serialize(new { effectId = effect.Id });
        return IntegrationJobFactory.New(new IntegrationJobRequest(effect.TenantId, effect.ConnectionId, MarketplaceJobTypes.ExternalEffectReconcile, payload, JobDedupKey(effect.Id), $"effect-reconcile:{effect.Id:N}", availableAt)
        {
            Priority = JobPriorityPolicy.UserAction,
            TriggerType = "user",
            LockGroup = LockGroup(effect.Action),
            CreatedAt = now
        });
    }
}

// Daily (and longer) scheduled jobs run in the Istanbul afternoon, 14:00-17:00, instead of drifting to whatever
// hour the worker last started at. The policy's jitter shifts the start inside the window. A policy that
// missed a whole window (the worker was down all afternoon) runs at once.
public static class DailyScheduleWindowPolicy
{
    public const int DailyIntervalSeconds = 86_400;
    public static readonly TimeSpan IstanbulOffset = TurkeyClock.Offset;
    public static readonly TimeSpan WindowStart = TimeSpan.FromHours(14);
    public static readonly TimeSpan WindowEnd = TimeSpan.FromHours(17);

    public static bool Applies(int intervalSeconds) => intervalSeconds >= DailyIntervalSeconds;

    public static bool IsDue(DateTimeOffset now, DateTimeOffset? lastScheduledAt, int intervalSeconds, int jitterSeconds)
    {
        var local = now.ToOffset(IstanbulOffset);
        var day = new DateTimeOffset(local.Year, local.Month, local.Day, 0, 0, 0, IstanbulOffset);
        var windowLength = WindowEnd - WindowStart;
        var start = day + WindowStart + TimeSpan.FromSeconds(Math.Clamp(jitterSeconds, 0, (int)windowLength.TotalSeconds / 2));
        var inWindow = now >= start && now < day + WindowEnd;
        if (lastScheduledAt is not { } last) return inWindow;
        var interval = TimeSpan.FromSeconds(intervalSeconds);
        if (now - last >= interval + TimeSpan.FromDays(1)) return true;
        return inWindow && last < start && now - last >= interval - windowLength;
    }
}

// An e-invoice is usually accepted by the provider within seconds to a minute of submission.
public static class InvoicePendingPolicy
{
    public static TimeSpan? QuickRecheck(TimeSpan pendingFor) =>
        pendingFor < TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(10)
        : pendingFor < TimeSpan.FromMinutes(2) ? TimeSpan.FromSeconds(30)
        : pendingFor < TimeSpan.FromMinutes(5) ? TimeSpan.FromSeconds(60)
        : null;
}

// Questions arrive a few times a month. The question check doubles its interval for every half
// hour without a new question, up to ten minutes, and returns to its base when one arrives.
public static class QuestionCadencePolicy
{
    public const int MaximumSeconds = 600;
    public static readonly TimeSpan QuietStep = TimeSpan.FromMinutes(30);

    // The ceiling is the policy's own idle interval when the user set one (SyncCadencePolicy).
    public static int IntervalSeconds(int baseSeconds, DateTimeOffset? lastQuestionAt, DateTimeOffset now, int maximumSeconds = MaximumSeconds)
    {
        if (baseSeconds >= maximumSeconds) return baseSeconds;
        var quietSteps = lastQuestionAt is { } last ? (int)Math.Clamp((now - last) / QuietStep, 0, 8) : 8;
        var stretched = baseSeconds * (1L << quietSteps);
        return (int)Math.Min(stretched, maximumSeconds);
    }
}

// How often a connection's returns are read (review of 1 Nov 2026: returns were read every three minutes on five
// connections, about 2,400 jobs a day for two real changes). Ten minutes is the base. Hepsiburada's notifications carry
// claim events (PUT /claims/..., POST /claims/packages), so while they are healthy the read is a safety net of half an
// hour with an open claim and an hour without. Trendyol's notifications carry order packages only (subscribedStatuses
// lists package statuses; no claim event was ever received), so Trendyol, like n11, Pazarama and PTT AVM, reads on its
// own cadence: ten minutes while a claim is open, stretching to twenty after a day and thirty after a week without a
// new claim. A longer configured cadence stays.
public static class ReturnCadencePolicy
{
    public const int BaseSeconds = 600;
    public const int QuietSeconds = 1200;
    public const int LongQuietSeconds = 1800;
    public const int NotifiedOpenSeconds = 1800;
    public const int NotifiedQuietSeconds = 3600;
    public static readonly TimeSpan QuietAfter = TimeSpan.FromDays(1);
    public static readonly TimeSpan LongQuietAfter = TimeSpan.FromDays(7);

    // The claim states that still move on the marketplace; Approved, Rejected, Completed and Cancelled are settled.
    public static bool IsOpen(ReturnClaimStatus status) => status is ReturnClaimStatus.Requested or ReturnClaimStatus.AwaitingShipment
        or ReturnClaimStatus.InTransit or ReturnClaimStatus.ActionRequired or ReturnClaimStatus.Disputed or ReturnClaimStatus.Suspended;

    public static bool NotificationsCarryClaims(string? platformCode) =>
        string.Equals(platformCode?.Trim(), PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase);

    // The longest step of the platform: Hepsiburada's notified quiet hour, else the week-quiet half hour.
    public static int DefaultCeilingSeconds(string? platformCode) =>
        NotificationsCarryClaims(platformCode) ? NotifiedQuietSeconds : LongQuietSeconds;

    // The ceiling is the policy's idle interval when the user set one (SyncCadencePolicy): the longest step becomes
    // it and no step goes past it; without one the steps above apply as they are.
    public static int IntervalSeconds(int policySeconds, string? platformCode, bool notificationsHealthy, bool hasOpenReturns, DateTimeOffset? lastNewReturnAt, DateTimeOffset now, int? ceilingSeconds = null)
    {
        var floor = Math.Max(policySeconds, BaseSeconds);
        var ceiling = ceilingSeconds ?? DefaultCeilingSeconds(platformCode);
        int Step(int seconds) => Math.Max(floor, Math.Min(seconds, ceiling));
        var notified = NotificationsCarryClaims(platformCode);
        if (notificationsHealthy && notified)
            return hasOpenReturns ? Step(NotifiedOpenSeconds) : Math.Max(floor, ceiling);
        if (hasOpenReturns) return floor;
        var quiet = lastNewReturnAt is { } last ? now - last : TimeSpan.MaxValue;
        if (quiet >= LongQuietAfter) return notified ? Step(LongQuietSeconds) : Math.Max(floor, ceiling);
        if (quiet >= QuietAfter) return Step(QuietSeconds);
        return floor;
    }

    // The longest cadence the read can have, by which the panel judges whether it is late.
    public static int MaximumSeconds(string? platformCode, int policySeconds, int? ceilingSeconds = null) =>
        Math.Max(Math.Max(policySeconds, BaseSeconds), ceilingSeconds ?? DefaultCeilingSeconds(platformCode));
}

// PTT AVM has no return service: a return is an order line in "iade" status, read through the order date windows. A
// run reads the last two days (PttAvmOrderHistoryPolicy.StartDay); the whole three months are read again every six
// hours (four times a day), so a return on an older order is still seen the same day.
public static class PttAvmReturnReadPolicy
{
    public static readonly TimeSpan WideInterval = TimeSpan.FromHours(6);

    public static bool WideReadDue(bool full, DateTimeOffset? lastWideReadAt, DateTimeOffset now) =>
        full || lastWideReadAt is not { } last || now - last >= WideInterval;
}

// n11 and Pazarama list claims by request date only, so a claim's later status changes are seen
// only by re-reading older requests. Every run reads the last two days (new claims); the 45-day
// re-read for status changes runs every 30 minutes instead of every three.
public static class ReturnRereadPolicy
{
    public const string WideCursorResource = "RETURNS_WIDE";
    public const int NarrowDays = 2;
    public static readonly TimeSpan WideInterval = TimeSpan.FromMinutes(30);

    public static int LookbackDays(bool full, int initialDays, int wideDays, DateTimeOffset? lastWideReadAt, DateTimeOffset now) =>
        full ? initialDays
        : lastWideReadAt is not { } last || now - last >= WideInterval ? wideDays
        : NarrowDays;
}

public enum PlatformHistoryKind { Orders, Returns, Questions }

// How far back a new connection's first import reads: as far as the marketplace keeps each kind of
// data, but never more than three months (the Trendyol order stream's limit). Hepsiburada keeps
// orders for one month, and its returns and questions are read for the same month.
public static class PlatformHistoryLimits
{
    public const int MaxInitialMonths = 3;

    public static int InitialMonths(string? platformCode, PlatformHistoryKind kind) =>
        platformCode?.Trim().ToUpperInvariant() == PlatformCodes.Hepsiburada ? 1 : MaxInitialMonths;

    public static DateTimeOffset InitialStart(string? platformCode, PlatformHistoryKind kind, DateTimeOffset now) =>
        now.AddMonths(-InitialMonths(platformCode, kind));
}

// The path below a webhook's base address names the event kind for Hepsiburada. Orders:
// POST /orders, POST /packages, PUT /lineitems/{id}/cancel, PUT /packages/{number}/unpack,
// /intransit, /deliver, /undeliver, PUT /orders/{number}/shippingaddress. Claims:
// PUT /claims/awaitingaction, /claims/awaitingpreapproval, /claims/accept, /claims/reject,
// POST /claims/packages.
public static class WebhookEventPath
{
    public const string Header = "X-Ravencia-Event-Path";
    private static readonly string[] HepsiburadaOrderEvents =
        ["orders", "packages", "cancel", "unpack", "intransit", "deliver", "undeliver", "shippingaddress"];

    public static string? Normalize(string? path)
    {
        var value = path?.Trim().Trim('/').ToLowerInvariant();
        return string.IsNullOrWhiteSpace(value) || value.Length > 120 ? null : value;
    }

    public static bool IsHepsiburadaClaimEvent(string? path) =>
        Normalize(path) is { } value && (value == "claims" || value.StartsWith("claims/", StringComparison.Ordinal));

    // The last segment names an order event; anything under claims/ is a claim event.
    public static bool IsHepsiburadaOrderEvent(string? path) =>
        Normalize(path) is { } value && !IsHepsiburadaClaimEvent(value)
        && HepsiburadaOrderEvents.Contains(value[(value.LastIndexOf('/') + 1)..], StringComparer.Ordinal);
}

public sealed record CancellationReadWindow(DateTimeOffset Since, bool Wide);

// Hepsiburada keeps its cancelled-order list for a month. The open-order scan already re-reads open
// orders, so the list is a cross-check: the last day every 15 minutes, the month once a day.
public static class HepsiburadaCancellationPolicy
{
    public const string CursorResource = "ORDER_CANCELLATIONS";
    public const string WideCursorResource = "ORDER_CANCELLATIONS_WIDE";
    public const int MaxPages = 20;
    public const int MaxReadsPerRun = 25;
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan WideInterval = TimeSpan.FromDays(1);

    // The mark the wide cursor carries after a wide read stopped at its page cap (B-10, 25 Nov 2026): the next run reads
    // the last day instead, so a month too long for one read never keeps the new cancellations unread; the run after
    // that tries the month again.
    public const string WideStoppedMark = "WIDE_STOPPED";

    public static CancellationReadWindow? Window(DateTimeOffset? lastReadAt, DateTimeOffset? lastWideReadAt, DateTimeOffset now, bool wideStopped = false)
    {
        if (!wideStopped && (lastWideReadAt is not { } wide || now - wide >= WideInterval)) return new(now.AddDays(-30), true);
        if (lastReadAt is { } last && now - last < Interval) return null;
        return new(now.AddDays(-1), false);
    }
}

// Pazarama lists orders by order date with their current item statuses. Open orders beyond one
// run's per-order batch are read through the order-date windows of the last three months that
// hold them (older open orders keep the per-order read).
public static class PazaramaOpenOrderPolicy
{
    public const int MaxPagesPerWindow = 50;

    public static DateTime? StartDay(IReadOnlyCollection<DateTimeOffset> openOrderedAt, int batchSize, DateTimeOffset now)
    {
        var floor = now.AddMonths(-PazaramaOrderHistoryPolicy.InitialLookbackMonths);
        var recent = openOrderedAt.Where(orderedAt => orderedAt >= floor).ToArray();
        if (recent.Length <= batchSize) return null;
        return recent.Min().ToOffset(PazaramaOrderHistoryPolicy.TurkeyOffset).Date;
    }
}

// Hepsiburada can package an order within a minute of payment, before the paid-order feed is read.
// Package rows and the missing-invoice list then name orders the panel lacks; those are read by
// order number, a few per run.
public static class HepsiburadaPackagePolicy
{
    public const string OrderToReadCode = "HEPSIBURADA_PACKAGE_ORDER_TO_READ";
    // A package row without its order, id or event time; the order read that brings the package closes its record.
    public const string OrderLinkMissingCode = "HEPSIBURADA_PACKAGE_ORDER_LINK_MISSING";
    public const int MaxOrderReadsPerRun = 10;
    // New orders and open packages are read every run; the shipped, delivered and undelivered lists (three
    // more requests a run) change rarely and are read every five minutes at most, or on a full read.
    public const string StatusListsCursorResource = "HEPSIBURADA_PACKAGE_STATUS_LISTS";
    public static readonly TimeSpan StatusListInterval = TimeSpan.FromMinutes(5);

    public static bool ShouldReadStatusLists(DateTimeOffset? lastReadAt, DateTimeOffset now, bool fullRead) =>
        fullRead || lastReadAt is null || now - lastReadAt.Value >= StatusListInterval;
}

// The cadence the panel lets a user choose for a scheduled read, bounded by the marketplace's quotas and query windows
// (docs/PAZARYERI-VERI-CEKIMI-PLANI.md §2), and how the read thins out while nothing happens. The scheduler and the
// panel both read the cadence from here, so the panel shows the interval the worker actually keeps.
public static class SyncCadencePolicy
{
    // RequestsPerRun, RequestsPerMinute: what one run costs and what the marketplace accepts a minute from one store, where Basis states both.
    public sealed record Bounds(int MinimumSeconds, int MaximumSeconds, string Basis, int? RequestsPerRun = null, int? RequestsPerMinute = null);

    // Thins out while the marketplace's order notifications are healthy (polling is then only the safety net).
    public const string IdleWebhook = "WEBHOOK";
    // Thins out for every half hour without a new question (QuestionCadencePolicy).
    public const string IdleQuiet = "QUIET";
    // Thins out while no return is open, no new return came for a day or a week, or Hepsiburada's notifications bring
    // the claims (ReturnCadencePolicy).
    public const string IdleReturns = "RETURNS";
    // A test (stage) connection is read every ten minutes at most (ScheduledOrderPollingCadencePolicy).
    public const int StageMinimumIntervalSeconds = 600;

    // Null: the policy has no user-chosen cadence (write permissions, the nightly link verification, product import).
    // Upper bounds: a hot read (new orders, returns, questions) never waits more than an hour, so stock and answers stay
    // current; a scan of open records at most six hours; a reconciliation re-reads a window and may wait up to that window.
    public static Bounds? For(string? platformCode, string resourceType)
    {
        var platform = platformCode?.Trim().ToUpperInvariant() ?? "";
        if (MarketplaceExternalWritePolicies.IsPermissionPolicy(resourceType) || resourceType is "LISTING_VERIFY" or "PRODUCTS") return null;
        return (platform, resourceType) switch
        {
            (PlatformCodes.Trendyol, "ORDERS") => new(60, 3600, "Trendyol sipariş servisleri dakikada 30 isteği paylaşır; yeni sipariş turu yaklaşık 4 istek, ön plan payı dakikada 12.", 4, 30),
            (PlatformCodes.Trendyol, "ORDER_LIFECYCLE") => new(900, 21_600, "Açık paketler 50'lik gruplarla okunur; dakikada 30 isteklik sipariş kotasının arka plan payını (18/dk) kullanır."),
            (PlatformCodes.Trendyol, "ORDER_RECOVERY") => new(900, 21_600, "Sipariş kotasının arka plan payını (18/dk) kullanır."),
            (PlatformCodes.Trendyol, "ORDER_INVOICE_RECONCILIATION") => new(900, 21_600, "Bir tur sipariş kotasını dakikalarca kullanır; daha sık çalışırsa yeni sipariş okumalarını geciktirir."),
            (PlatformCodes.Trendyol, "ORDER_RECONCILE_SHORT" or "RETURN_RECONCILE_SHORT") => new(1800, 21_600, "Son günü baştan okur; sipariş kotasının arka plan payını kullanır."),
            (PlatformCodes.Trendyol, "QUESTIONS") => new(60, 3600, "Trendyol soru servisi dakikada 1.000 okuma kabul eder."),
            (PlatformCodes.Hepsiburada, "ORDERS") => new(60, 3600, "Hepsiburada sipariş servisleri saniyede 1.000 istek kabul eder; yeni sipariş turu yaklaşık 2 istek.", 2, 60_000),
            (PlatformCodes.Hepsiburada, "ORDER_LIFECYCLE") => new(60, 21_600, "Hepsiburada sipariş servisleri saniyede 1.000 istek kabul eder; açık sipariş turu yaklaşık 22 istek.", 22, 60_000),
            (PlatformCodes.Hepsiburada, "ORDER_INVOICE_RECONCILIATION") => new(300, 21_600, "Eksik fatura listesi ve teslim edilen siparişler 1-2 istekle okunur."),
            (PlatformCodes.N11, "ORDERS") => new(60, 3600, "N11 sipariş servisi dakikada 1.000 istek kabul eder."),
            (PlatformCodes.N11, "QUESTIONS") => new(120, 3600, "N11 soru listesi dakikada yalnız 1 kez okunabilir."),
            (PlatformCodes.Pazarama, "ORDERS") => new(60, 3600, "Pazarama sipariş okuması dakikada 60 istekle sınırlı tutulur."),
            (PlatformCodes.Pazarama, "ORDER_LIFECYCLE") => new(120, 21_600, "Pazarama açık siparişleri tek tek okunur; sipariş dışı okumalar dakikada 30 istekle sınırlı tutulur."),
            (PlatformCodes.Pazarama, "QUESTIONS") => new(120, 3600, "Pazarama sipariş dışı okumaları dakikada 30 istekle sınırlı tutulur."),
            (PlatformCodes.PttAvm, "ORDERS") => new(60, 3600, "PttAVM okuma kotası belgelemiyor; bir istek tüm sipariş tarihi penceresini döndürür."),
            (PlatformCodes.PttAvm, "ORDER_LIFECYCLE") => new(300, 21_600, "PttAVM açık siparişleri 40 günlük pencerelerle tümden okunur."),
            (PlatformCodes.Shopify, "ORDERS") => new(60, 3600, "Shopify saniyede 2 istek kabul eder; yeni sipariş turu 1 istek.", 1, 120),
            // The worker reads returns every ten minutes at most (ReturnCadencePolicy.BaseSeconds) on every marketplace.
            (_, "RETURNS") => new(ReturnCadencePolicy.BaseSeconds, 3600, "İade talepleri en sık 10 dakikada bir okunur; seyrek gelirler ve açık iade yokken okuma ayrıca seyrekleşir."),
            (_, "ORDERS" or "QUESTIONS") => new(60, 3600, "Yeni kayıtlar en geç bir saatte okunur."),
            // Only Trendyol has it; the cargo job itself asks at most every half an hour (TrendyolCargoInfo:IntervalSeconds).
            (_, "ORDER_CARGO_INFO") => new(1800, 21_600, "Teslim edilmiş, kargo bilgisi eksik paketler tek tek sorulur; tur en sık yarım saatte bir çalışır."),
            (_, "ORDER_LIFECYCLE" or "RETURN_LIFECYCLE" or "ORDER_INVOICE_RECONCILIATION") => new(300, 21_600, "Açık kayıtlar en geç altı saatte bir taranır."),
            (_, "ORDER_RECOVERY") => new(900, 21_600, "Kaçan siparişler en geç altı saatte bir aranır."),
            (_, "ORDER_RECONCILE_SHORT" or "RETURN_RECONCILE_SHORT" or "STOCK_RECONCILE_SHORT") => new(900, 21_600, "Sipariş ve iadelerde son 24 saati baştan okur; bekleyen stok ve fiyat gönderiminde gönderilemeyenleri yeniden gönderir."),
            (_, "ORDER_RECONCILE_MEDIUM" or "RETURN_RECONCILE_MEDIUM" or "STOCK_RECONCILE_MEDIUM") => new(3600, 86_400, "Orta kontrol son günleri baştan okur."),
            (_, "ORDER_RECONCILE_DAILY" or "RETURN_RECONCILE_DAILY" or "STOCK_RECONCILE_DAILY") => new(21_600, 259_200, "Geniş kontrol son 90 günü baştan okur."),
            // Never below a day: the read has one slot a day (ReferenceReadSchedulePolicy), a shorter interval changed nothing.
            (_, "REFERENCE_DATA") => new(86_400, 259_200, "Kategori ağacı ve marka listesi büyüktür; en sık günde bir, 06:00–10:00 arasında okunur."),
            (_, "FINANCE") => new(3600, 259_200, "Cari hesap hareketleri gün içinde birkaç kez değişir."),
            _ => new(60, 259_200, "Uygulama sınırı.")
        };
    }

    public static string? IdleKind(string? platformCode, string resourceType) =>
        resourceType == "QUESTIONS" ? IdleQuiet
        : resourceType == "RETURNS" ? IdleReturns
        : platformCode?.Trim().ToUpperInvariant() is PlatformCodes.Trendyol or PlatformCodes.Hepsiburada or PlatformCodes.Shopify && WebhookPollingPolicy.StretchedIntervalSeconds(platformCode, resourceType) is not null ? IdleWebhook
        : null;

    public static int? DefaultIdleSeconds(string? platformCode, string resourceType) => IdleKind(platformCode, resourceType) switch
    {
        IdleQuiet => QuestionCadencePolicy.MaximumSeconds,
        IdleReturns => ReturnCadencePolicy.DefaultCeilingSeconds(platformCode),
        IdleWebhook => WebhookPollingPolicy.StretchedIntervalSeconds(platformCode, resourceType),
        _ => null
    };

    // The interval a thinned-out read reaches: the user's when set, else the application's; never below the base.
    public static int IdleSeconds(string? platformCode, string resourceType, int baseSeconds, int? configuredSeconds) =>
        Math.Max(baseSeconds, configuredSeconds ?? DefaultIdleSeconds(platformCode, resourceType) ?? baseSeconds);

    // The interval the scheduler keeps this pass: the base (a return read never below its ten-minute floor, a reference read never below a day), thinned
    // out while the idle rule applies, and never below the test-environment floor. The return inputs only matter to
    // RETURNS; webhookHealthy there means Hepsiburada's notifications carry the claims and are healthy.
    public static int EffectiveSeconds(string? platformCode, string resourceType, string? environment, int baseSeconds, bool idleEnabled, int? idleSeconds, bool webhookHealthy, DateTimeOffset? lastQuestionAt, DateTimeOffset now, bool hasOpenReturns = true, DateTimeOffset? lastNewReturnAt = null)
    {
        // An interval of 6 or 12 hours saved before the reference read got its one slot a day still reads once a day.
        var floor = resourceType switch { "RETURNS" => ReturnCadencePolicy.BaseSeconds, "REFERENCE_DATA" => DailyScheduleWindowPolicy.DailyIntervalSeconds, _ => 0 };
        var interval = Math.Max(baseSeconds, floor);
        if (idleEnabled)
        {
            var kind = IdleKind(platformCode, resourceType);
            var ceiling = IdleSeconds(platformCode, resourceType, interval, idleSeconds);
            if (kind == IdleQuiet) interval = QuestionCadencePolicy.IntervalSeconds(interval, lastQuestionAt, now, ceiling);
            else if (kind == IdleReturns) interval = ReturnCadencePolicy.IntervalSeconds(interval, platformCode, webhookHealthy, hasOpenReturns, lastNewReturnAt, now, ceiling);
            else if (kind == IdleWebhook && webhookHealthy) interval = ceiling;
        }
        return string.Equals(environment, "STAGE", StringComparison.OrdinalIgnoreCase) ? Math.Max(interval, StageMinimumIntervalSeconds) : interval;
    }
}
