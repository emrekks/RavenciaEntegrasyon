using System.Text.Json;

namespace MarketplaceHub.Application;

// LastProbedAt is the last read that succeeded (the next read starts there); LastRejectedAt the last 400/404, which only
// spaces the next try. ConsecutiveRejections counts the 400/404 answers since the last successful read (IND-005). Stored only when not 0, so a storefront with no refusal keeps the JSON it had.
public sealed record TrendyolStorefrontActivity(DateTimeOffset? LastOrderAt, DateTimeOffset? LastProbedAt, DateTimeOffset? PausedUntil = null, DateTimeOffset? LastRejectedAt = null, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int ConsecutiveRejections = 0)
{
    public DateTimeOffset? LastTriedAt => LastRejectedAt is { } rejected && (LastProbedAt is not { } probed || rejected > probed) ? rejected : LastProbedAt;
}

// Trendyol serves international orders under separate storefront headers, and every stream
// request is spaced five seconds apart. Order reads therefore visit Türkiye and the storefronts
// that had an order in the last 90 days; each other storefront is probed now and then (one per
// run) over the time since its last probe, so a storefront that starts selling becomes active.
public static class TrendyolStorefrontPolicy
{
    public const string CursorResource = "TRENDYOL_STOREFRONTS";
    public const string Home = "TR";
    // Storefronts in Trendyol's published list, plus AZ: Trendyol lists it among the micro-export country codes (offline
    // docs, "Mikro ihracat siparişleri için ülke kodu bilgileri") and the owner counts it as a cross-border storefront
    // (SA, AZ, BG, RO, GR, AE), so it is probed like the others. QA, OM and BH are read only once they have orders.
    public static readonly string[] Listed = ["TR", "DE", "SA", "AE", "GR", "SK", "RO", "CZ", "BG", "KW", "AZ"];
    public static readonly TimeSpan ActiveFor = TimeSpan.FromDays(90);
    public static readonly TimeSpan ListedProbeInterval = TimeSpan.FromHours(6);
    public static readonly TimeSpan UnlistedProbeInterval = TimeSpan.FromHours(24);
    public static readonly TimeSpan UnlistedRejectionPause = TimeSpan.FromDays(30);
    public static readonly TimeSpan MaximumProbeWindow = TimeSpan.FromDays(14);

    public static bool IsListed(string code) => Listed.Contains(code, StringComparer.OrdinalIgnoreCase);

    // Storefronts read regularly (new-order runs: Hot every run, the rest by DueQuiet): Türkiye and those with an
    // order in the last 90 days.
    public static IReadOnlyList<string> Active(IReadOnlyList<string> codes, IReadOnlyDictionary<string, TrendyolStorefrontActivity> activity, DateTimeOffset now) =>
        codes.Where(code => string.Equals(code, Home, StringComparison.OrdinalIgnoreCase)
            || activity.TryGetValue(code, out var seen)
                && seen.LastOrderAt is { } lastOrder && now - lastOrder <= ActiveFor
                && !(seen.PausedUntil > now))
            .ToArray();

    // Every stream request takes a place in the foreground order quota (12 a minute at the base tier), and a new-order
    // read holds the connection's orders lock throughout: reading all seven live storefronts on every run kept the lock
    // ~30 s for nothing but token waits, and the webhooks waited behind it (audit 2026-10-24 Q2; the quota was one
    // request every 6 s after the first two until 30 Dec 2026).
    // A run therefore reads Türkiye and the storefronts that sold in the last day; an active storefront quiet for a
    // day is read on its own, over the time since its last read, at most QuietReadsPerRun per run and each at most
    // every QuietReadInterval. With six quiet storefronts and a run every few minutes that is about hourly; webhooks
    // still deliver their orders at once and the 1-day reconciliation reads every active storefront.
    public static readonly TimeSpan HotFor = TimeSpan.FromDays(1);
    public static readonly TimeSpan QuietReadInterval = TimeSpan.FromMinutes(30);
    public const int QuietReadsPerRun = 1;

    // Storefronts read on every new-order run: Türkiye and the active ones with an order in the last day.
    public static IReadOnlyList<string> Hot(IReadOnlyList<string> codes, IReadOnlyDictionary<string, TrendyolStorefrontActivity> activity, DateTimeOffset now) =>
        Active(codes, activity, now)
            .Where(code => string.Equals(code, Home, StringComparison.OrdinalIgnoreCase)
                || activity.TryGetValue(code, out var seen) && seen.LastOrderAt is { } lastOrder && now - lastOrder <= HotFor)
            .ToArray();

    // The active storefronts outside Hot whose last read is due, longest overdue first, at most QuietReadsPerRun.
    public static IReadOnlyList<string> DueQuiet(IReadOnlyList<string> codes, IReadOnlyDictionary<string, TrendyolStorefrontActivity> activity, DateTimeOffset now)
    {
        var hot = Hot(codes, activity, now);
        return Active(codes, activity, now)
            .Where(code => !hot.Contains(code, StringComparer.OrdinalIgnoreCase))
            .Select(code => (Code: code, Seen: activity.GetValueOrDefault(code)))
            .Where(item => item.Seen?.LastTriedAt is not { } read || now - read >= QuietReadInterval)
            .OrderBy(item => item.Seen?.LastTriedAt ?? DateTimeOffset.MinValue)
            .Select(item => item.Code)
            .Take(QuietReadsPerRun)
            .ToArray();
    }

    // Storefronts read by a full scan: every storefront except those paused after a rejection.
    public static IReadOnlyList<string> Readable(IReadOnlyList<string> codes, IReadOnlyDictionary<string, TrendyolStorefrontActivity> activity, DateTimeOffset now) =>
        codes.Where(code => string.Equals(code, Home, StringComparison.OrdinalIgnoreCase)
            || !(activity.TryGetValue(code, out var seen) && seen.PausedUntil > now))
            .ToArray();

    // The inactive storefront whose probe is longest overdue, or none.
    public static string? NextProbe(IReadOnlyList<string> codes, IReadOnlyDictionary<string, TrendyolStorefrontActivity> activity, DateTimeOffset now)
    {
        var active = Active(codes, activity, now);
        return codes
            .Where(code => !active.Contains(code, StringComparer.OrdinalIgnoreCase))
            .Select(code => (Code: code, Seen: activity.GetValueOrDefault(code)))
            .Where(item => !(item.Seen?.PausedUntil > now)
                && (item.Seen?.LastTriedAt is not { } probed
                    || now - probed >= (IsListed(item.Code) ? ListedProbeInterval : UnlistedProbeInterval)))
            .OrderBy(item => item.Seen?.LastTriedAt ?? DateTimeOffset.MinValue)
            .Select(item => item.Code)
            .FirstOrDefault();
    }

    // A probe reads the time since the storefront's last probe, at most one stream window.
    public static DateTimeOffset ProbeStart(TrendyolStorefrontActivity? seen, DateTimeOffset now, TimeSpan overlap)
    {
        var oldest = now - MaximumProbeWindow;
        var start = (seen?.LastProbedAt ?? oldest) - overlap;
        return start < oldest ? oldest : start;
    }

    public static TrendyolStorefrontActivity Read(TrendyolStorefrontActivity? seen, DateTimeOffset now, bool receivedOrders) =>
        new(receivedOrders ? now : seen?.LastOrderAt, now, null);

    // A storefront the seller does not have answers 400/404. Listed ones are simply tried again later; unlisted ones are
    // left alone for 30 days. The last successful read stays: a 400/404 that passes is
    // followed by a read from that read on, so the time between is not skipped. Before 6 Nov 2026 the rejection moved
    // LastProbedAt to now and the next read of a quiet storefront started there.
    public static TrendyolStorefrontActivity Rejected(string code, TrendyolStorefrontActivity? seen, DateTimeOffset now) =>
        new(seen?.LastOrderAt, seen?.LastProbedAt, IsListed(code) ? null : now + UnlistedRejectionPause, now, (seen?.ConsecutiveRejections ?? 0) + 1);

    // IND-005 (audit 6 Dec 2026): in a new-order run a 400/404 of a storefront that never sold (or not in the last 90 days)
    // is the storefront the seller does not have, and the run goes on without it as before. A storefront that sold in the
    // last 90 days refusing once is taken as passing: the run is retried and its window is not counted as read; only
    // after RejectionsBeforeSkip refusals in a row is it skipped like an absent one. `rejected` is the activity after
    // Rejected (its count already includes this refusal).
    public const int RejectionsBeforeSkip = 3;

    public static bool SkipsRejectedStorefront(TrendyolStorefrontActivity rejected, DateTimeOffset now) =>
        rejected.LastOrderAt is not { } lastOrder || now - lastOrder > ActiveFor || rejected.ConsecutiveRejections >= RejectionsBeforeSkip;
}

// Where a targeted Trendyol read looks. Order V2 keeps one month of packages and takes at most
// two weeks per request; the order stream keeps three months and filters by last change.
public sealed record TrendyolPackageRef(string ExternalPackageId, DateTimeOffset OrderedAt, string? StoreFrontCode);

public static class TrendyolLookupPolicy
{
    public const string HomeStoreFront = "TR";
    public const int PackageBatchSize = 50;
    public static readonly TimeSpan V2History = TimeSpan.FromDays(30);
    public static readonly TimeSpan V2MaximumSpan = TimeSpan.FromDays(14);
    public static readonly TimeSpan StreamMargin = TimeSpan.FromDays(6);

    // A known order is read from its own storefront; an unknown one from every storefront, Türkiye first.
    public static IReadOnlyList<string> Storefronts(OrderLookupHint? hint, IReadOnlyList<string> codes) =>
        hint?.StoreFrontCode is { Length: > 0 } code ? [code.Trim().ToUpperInvariant()] : codes;

    // The last two weeks for an unknown or recent order, the two weeks from its order date for a
    // two-to-four-week-old order, and no V2 read at all for an order older than a month.
    public static (DateTimeOffset Start, DateTimeOffset End)? V2Window(OrderLookupHint? hint, DateTimeOffset now)
    {
        if (hint?.OrderedAt is not { } orderedAt || orderedAt >= now - V2MaximumSpan) return (now - V2MaximumSpan, now);
        var oldest = now - V2History;
        if (orderedAt < oldest) return null;
        var start = orderedAt.AddDays(-1);
        if (start < oldest) start = oldest;
        var end = start + V2MaximumSpan;
        return (start, end > now ? now : end);
    }

    // Packages read together by Order V2: one storefront, at most 50 IDs, and order dates one
    // request window covers (any dates within the last two weeks, otherwise a 13-day span).
    public static IReadOnlyList<(IReadOnlyList<string> PackageIds, OrderLookupHint Hint)> PackageBatches(IEnumerable<TrendyolPackageRef> packages, DateTimeOffset now)
    {
        var batches = new List<(IReadOnlyList<string>, OrderLookupHint)>();
        foreach (var storefront in packages.GroupBy(package => package.StoreFrontCode?.Trim().ToUpperInvariant()))
        {
            var batch = new List<TrendyolPackageRef>();
            void Flush()
            {
                if (batch.Count == 0) return;
                batches.Add((batch.Select(package => package.ExternalPackageId).ToArray(), new OrderLookupHint(batch[0].OrderedAt, null, storefront.Key)));
                batch = [];
            }
            foreach (var package in storefront.OrderBy(package => package.OrderedAt))
            {
                var fits = batch.Count == 0
                    || batch.Count < PackageBatchSize
                        && (batch[0].OrderedAt >= now - V2MaximumSpan || package.OrderedAt - batch[0].OrderedAt <= V2MaximumSpan - TimeSpan.FromDays(1));
                if (!fits) Flush();
                batch.Add(package);
            }
            Flush();
        }
        return batches;
    }

    // A known order V2 cannot serve is read from the stream six days either side of its last
    // recorded change; an order whose last change is older than the stream keeps is not read. An order known only from its
    // return claim carries no change time (TrendyolJsonMapper.OrderFromReturnClaim stores the epoch): its order date stands in.
    public static (DateTimeOffset Start, DateTimeOffset End)? StreamWindow(OrderLookupHint? hint, DateTimeOffset now)
    {
        if ((hint?.LastModifiedAt is { } changed && changed > DateTimeOffset.UnixEpoch ? changed : hint?.OrderedAt) is not { } anchor) return null;
        var oldest = now.AddMonths(-TrendyolOrderHistoryPolicy.StreamInitialLookbackMonths);
        if (anchor < oldest || anchor > now) return anchor > now ? (now - StreamMargin, now) : null;
        var start = anchor - StreamMargin;
        var end = anchor + StreamMargin;
        return (start < oldest ? oldest : start, end > now ? now : end);
    }
}

// While a marketplace's order notifications arrive, polling is only the safety net and runs every
// eight minutes instead of three. A notification path is unhealthy once an order polling brought has
// waited two minutes without any notification since (so a missed order is noticed within ten
// minutes), or when polling found two orders the notifications had missed within a day; polling then
// returns to its own cadence.
public static class WebhookPollingPolicy
{
    public const string HealthCursorResource = "WEBHOOK_HEALTH";
    public static readonly TimeSpan SilenceLimit = TimeSpan.FromHours(6);
    public static readonly TimeSpan GapWindow = TimeSpan.FromHours(24);
    public static readonly TimeSpan RegistrationGrace = TimeSpan.FromMinutes(10);
    public const int GapLimit = 2;
    // A change whose notification never came is still read within eight minutes.
    public const int SafetyNetSeconds = 480;

    // Trendyol and Shopify order reads return every change by its last-modified time, cancellations
    // included, so with notifications their open-order scan only has to run hourly. Hepsiburada's
    // cancellations and package changes are read by its open-order scan alone, which keeps its cadence.
    public static int? StretchedIntervalSeconds(string? platformCode, string resourceType) => resourceType switch
    {
        "ORDERS" => SafetyNetSeconds,
        "ORDER_RECOVERY" => 3600,
        "ORDER_LIFECYCLE" when !string.Equals(platformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase) => 3600,
        _ => null
    };

    // Where a connection's new orders come from, as the price/stock monitor shows it: notifications (the scheduled read
    // is a safety net), the scheduled read because the notifications are not healthy (it runs at its own short
    // cadence again), or the scheduled read alone (no notifications set up).
    public const string OrderSourceWebhook = "WEBHOOK";
    public const string OrderSourceWebhookFallback = "WEBHOOK_FALLBACK";
    public const string OrderSourcePolling = "POLLING";

    public static string OrderSource(bool hasSubscription, bool healthy) =>
        !hasSubscription ? OrderSourcePolling : healthy ? OrderSourceWebhook : OrderSourceWebhookFallback;

    // The cadence the scheduler actually reads new orders at: the policy's, stretched to the safety net while the
    // notifications are healthy.
    public static int EffectiveOrderIntervalSeconds(string? platformCode, int policyIntervalSeconds, bool healthy) =>
        healthy && StretchedIntervalSeconds(platformCode, "ORDERS") is { } stretched ? Math.Max(policyIntervalSeconds, stretched) : policyIntervalSeconds;

    // Silence alone says nothing: a store without orders has a quiet webhook, not a broken one. An order the
    // panel has held for a while with no notification since shows that orders come and notifications do not;
    // the next notification makes the webhook healthy again at once.
    public static bool IsHealthy(DateTimeOffset? lastReceivedAt, DateTimeOffset? registeredAt, IEnumerable<DateTimeOffset> gaps, DateTimeOffset now, bool unnotifiedOrder = false)
    {
        var lastSign = lastReceivedAt ?? registeredAt;
        if (lastSign is null || unnotifiedOrder) return false;
        return gaps.Count(gap => now - gap <= GapWindow) < GapLimit;
    }

    // A poll usually writes an order seconds before its notification arrives; one still without a notification
    // after this long was not notified.
    public static readonly TimeSpan NotificationWait = TimeSpan.FromMinutes(2);
    // The ingest job of a notification writes its order within about a minute of receiving it.
    public static readonly TimeSpan IngestGrace = TimeSpan.FromMinutes(2);

    // The orders that show notifications are not coming: written after the last notification, but not by it
    // (its ingest job writes its order moments after it was received), and held long enough for their own
    // notification to have come.
    public static (DateTimeOffset After, DateTimeOffset Before) UnnotifiedOrderWindow(DateTimeOffset lastSign, DateTimeOffset now) =>
        (lastSign + IngestGrace, now - NotificationWait);

    // An order polling inserted counts as missed only once the notifications had time to start.
    public static bool CountsAsGap(DateTimeOffset? registeredAt, DateTimeOffset now) =>
        registeredAt is { } registered && now - registered >= RegistrationGrace;

    // The one-minute poll usually reads a new order seconds before its notification arrives (measured: an order
    // inserted 20 s after it was placed, its notification 2 s later). Such an order is a race, not a miss; only an
    // order older than this when polling inserted it shows that the notifications did not bring it.
    public static readonly TimeSpan DeliveryGrace = TimeSpan.FromMinutes(10);

    public static DateTimeOffset MissedOrderCutoff(DateTimeOffset now) => now - DeliveryGrace;

    // Only an order placed before the notifications' last delivery is a miss: notifications arrived after it,
    // yet not its own. Orders placed while nothing was delivered (the server was shut for the night, the
    // webhook passive) are an outage, which the silence rule judges; counting them would spend one of the
    // day's two allowed misses every morning. Without any delivery yet nothing counts as missed.
    public static DateTimeOffset? MissedOrderCutoff(DateTimeOffset now, DateTimeOffset? lastReceivedAt)
    {
        if (lastReceivedAt is not { } lastDelivery) return null;
        var cutoff = now - DeliveryGrace;
        return lastDelivery < cutoff ? lastDelivery : cutoff;
    }
}

// A connection whose credentials were just entered or renewed is a draft until a test passes. When that test fails
// for a reason that comes and goes (a gateway block, a quota refusal, a marketplace fault, a timeout) it is run again
// every quarter hour on its own, so the connection does not stay a draft, its reads stopped, after the marketplace
// recovers. A refusal of the credentials themselves is not retried; the seller has to change them.
public static class ConnectionRetestPolicy
{
    // The retest's payload names its trigger, so the worker can skip it once a test by hand has taken the connection out of DRAFT.
    public const string PayloadTrigger = "draft-retest";
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    public static bool IsRetestPayload(string? payloadJson) => ConnectionAutoRecoveryPolicy.HasTrigger(payloadJson, PayloadTrigger);

    // The save tests its keys itself, within its own request; this long after it no test is coming any more.
    public static readonly TimeSpan OwnTestGrace = TimeSpan.FromMinutes(2);

    public static bool WasNeverTested(DateTimeOffset? credentialSavedAt, DateTimeOffset now) => credentialSavedAt is { } saved && now - saved >= OwnTestGrace;

    public static bool IsTransient(string? errorCode) =>
        errorCode is not null && (errorCode.EndsWith("_GATEWAY_BLOCKED", StringComparison.Ordinal)
            || errorCode.EndsWith("_RATE_LIMITED", StringComparison.Ordinal)
            || errorCode.EndsWith("_REMOTE_ERROR", StringComparison.Ordinal)
            || errorCode.EndsWith("_TIMEOUT", StringComparison.Ordinal)
            || errorCode.EndsWith("_NETWORK_ERROR", StringComparison.Ordinal)
            || errorCode is "REMOTE_TIMEOUT" or "REMOTE_UNAVAILABLE" or "REMOTE_RATE_LIMITED");

    // A marketplace's identity service can refuse good credentials while it is itself failing (Pazarama answered
    // "Oturum bilgileriniz alınamadı" with HTTP 400 during a Cloudflare outage). Such a refusal is retried only while
    // the credential the test used is still the active one, for at most a day after it was saved (the first refusal
    // follows its save), and with a doubling pause: the next retest waits as long as the credential had already
    // been refused (at least an hour), i.e. about 1, 2, 4, 8 and 16 hours after the save, five retests in all instead
    // of one every hour. After that, or once the seller saves new credentials, the seller's own test decides.
    public static readonly TimeSpan AuthRefusalInterval = TimeSpan.FromHours(1);
    public static readonly TimeSpan AuthRefusalWindow = TimeSpan.FromHours(24);

    public static bool IsAuthRefusal(string? errorCode) =>
        errorCode is not null && (errorCode.EndsWith("_CREDENTIALS_REJECTED", StringComparison.Ordinal)
            || errorCode.EndsWith("_ACCESS_DENIED", StringComparison.Ordinal)
            || errorCode is "CREDENTIALS_REJECTED" or "ACCESS_DENIED");

    // The stored error class (AdapterErrorClass name, PlatformConnection.LastErrorClass) decides, the same measure on
    // every marketplace: a quota or gateway refusal, a network fault or a server fault comes and goes; a refusal of the
    // credentials or access is an auth refusal. A row without a class (written before the class was kept, or a code the
    // panel set itself) falls back to the code's spelling.
    public static bool IsTransientClass(string? errorClass) =>
        errorClass is nameof(AdapterErrorClass.RateLimit) or nameof(AdapterErrorClass.TransientNetwork) or nameof(AdapterErrorClass.Remote5xx);

    public static bool IsAuthRefusalClass(string? errorClass) => errorClass is nameof(AdapterErrorClass.Authentication);

    // Whether a draft refused this way is tested again without its owner (how often: ShouldRetest).
    public static bool RetriesItself(string? lastErrorCode, string? lastErrorClass) =>
        string.IsNullOrWhiteSpace(lastErrorClass) ? IsTransient(lastErrorCode) || IsAuthRefusal(lastErrorCode) : IsTransientClass(lastErrorClass) || IsAuthRefusalClass(lastErrorClass);

    public static bool ShouldRetest(string status, DateTimeOffset? lastTestedAt, string? lastErrorCode, DateTimeOffset now, DateTimeOffset? credentialSavedAt = null) =>
        ShouldRetest(status, lastTestedAt, lastErrorCode, null, now, credentialSavedAt);

    public static bool ShouldRetest(string status, DateTimeOffset? lastTestedAt, string? lastErrorCode, string? lastErrorClass, DateTimeOffset now, DateTimeOffset? credentialSavedAt = null)
    {
        if (status != "DRAFT" || lastTestedAt is not { } tested) return false;
        var classKnown = !string.IsNullOrWhiteSpace(lastErrorClass);
        if (classKnown ? IsTransientClass(lastErrorClass) : IsTransient(lastErrorCode)) return now - tested >= Interval;
        return (classKnown ? IsAuthRefusalClass(lastErrorClass) : IsAuthRefusal(lastErrorCode))
            && credentialSavedAt is { } saved && saved <= tested
            && now - saved < AuthRefusalWindow
            && now - tested >= AuthRefusalPause(saved, tested);
    }

    // The pause before the next retest of a refused credential: as long as it had been refused when last tested
    // (tested - saved), never less than AuthRefusalInterval.
    public static TimeSpan AuthRefusalPause(DateTimeOffset credentialSavedAt, DateTimeOffset lastTestedAt) =>
        lastTestedAt - credentialSavedAt > AuthRefusalInterval ? lastTestedAt - credentialSavedAt : AuthRefusalInterval;
}

// A connection in use (ACTIVE, or VERIFIED and waiting for the seller to activate it) keeps its status when a sync read
// is refused (credentials, access, a gateway block) or a test fails: it only carries the error code, and the panel
// shows it as an error until a connection test passes. Such a connection is tested again on its own with the same
// test the panel's Test Et button queues: a quarter hour after the error was first seen (or after the last failed
// test), an hour after that retest, then every six hours while it keeps failing. A passing test clears the code and
// leaves the status as it was; a failing one records its own code, as a manual test does. A connection the seller
// disabled, hid or deleted, or one waiting for its first test (DRAFT, see ConnectionRetestPolicy), is never tested
// here, and a connection without an error code is never touched.
public static class ConnectionAutoRecoveryPolicy
{
    public const string DedupPrefix = "scheduled:connection-recover:";
    // The recovery test's payload names its trigger, so the worker can skip it when the connection no longer qualifies.
    public const string PayloadTrigger = "auto-recovery";
    public static readonly TimeSpan FirstPause = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan SecondPause = TimeSpan.FromHours(1);
    public static readonly TimeSpan SteadyPause = TimeSpan.FromHours(6);

    public static bool IsEligible(string? status, string? lastErrorCode) =>
        status is "ACTIVE" or "VERIFIED" && !string.IsNullOrWhiteSpace(lastErrorCode);

    // The pause before the next retest, by the number of recovery retests already queued since the last passing test.
    public static TimeSpan PauseAfter(int retestsSinceSuccess) => retestsSinceSuccess switch
    {
        <= 0 => FirstPause,
        1 => SecondPause,
        _ => SteadyPause
    };

    // The last probe is the newer of the last failed test (manual or automatic) and the last recovery retest queued;
    // without one, the first time the error was seen. Without either (its traces are gone) the error is old: due now.
    public static bool ShouldRetest(string? status, string? lastErrorCode, int retestsSinceSuccess, DateTimeOffset? lastProbeAt, DateTimeOffset? errorSeenAt, DateTimeOffset now)
    {
        if (!IsEligible(status, lastErrorCode)) return false;
        return (lastProbeAt ?? errorSeenAt) is not { } anchor || now - anchor >= PauseAfter(retestsSinceSuccess);
    }

    // A failed test is one newer than the last passing test.
    public static DateTimeOffset? FailedTestAt(DateTimeOffset? lastTestedAt, DateTimeOffset? lastSuccessAt) =>
        lastTestedAt is { } tested && (lastSuccessAt is not { } success || tested > success) ? tested : null;

    public static DateTimeOffset? Latest(DateTimeOffset? first, DateTimeOffset? second) =>
        first is null ? second : second is null ? first : first > second ? first : second;

    public static bool IsRecoveryPayload(string? payloadJson) => HasTrigger(payloadJson, PayloadTrigger);

    internal static bool HasTrigger(string? payloadJson, string name)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return false;
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("trigger", out var trigger)
                && trigger.ValueKind == JsonValueKind.String
                && string.Equals(trigger.GetString(), name, StringComparison.Ordinal);
        }
        catch (JsonException) { return false; }
    }
}
