namespace MarketplaceHub.Application;

// "Stok ve Fiyat Kontrolü" more often than once a day (plan of 5 Dec 2026, §3, phase S1): the pure rules of an hourly cycle.
// A cycle reads the marketplace, compares, decides per variant and sends only the differences it may send; it reads no
// proof of its own: the next cycle's read judges what it sent (K9). The day's deep run keeps the nightly rules unchanged.
// No database, no marketplace: the infrastructure (FullStockReconcileHourly) feeds them what it read.

// The kind of a run started by a schedule slot: null is the day's deep run (DAILY, WEEKLY, or the slot at the schedule's
// hour of a sub-daily one), Hourly every other slot of a sub-daily schedule.
public static class FullStockReconcileCycles
{
    public const string Hourly = "HOURLY";

    public static string? ForSlot(string frequency, int hour, DateTimeOffset slot) =>
        FullStockReconcilePolicy.IsDeepSlot(frequency, hour, slot) ? null : Hourly;
}

// What an hourly cycle decided for a variant the read found different or unknown (the line's Outcome, at most 40 chars).
// A line the cycle sends has no outcome until the next cycle's read judges it (NightlyReconcileOutcomes, K9).
public static class HourlyDecisions
{
    public const string Send = "SEND";
    // K2: the marketplace shows less stock than the panel; raised only once confirmed (order sync fresh, no order activity,
    // the same difference in the previous successful cycle).
    public const string WaitConfirmation = "HOURLY_WAIT_CONFIRMATION";
    // K2, parked: a raise only the order sync holds back, judged again in the same run once the order sync caught up (at most
    // HourlyReconcilePolicy.OrderSyncWait after the read). Counted as waiting for confirmation until then.
    public const string WaitOrderSync = "HOURLY_WAIT_ORDER_SYNC";
    // K3: a send of the offer in the last 15 minutes or one whose result is not known yet.
    public const string InFlight = "HOURLY_IN_FLIGHT";
    // K5: sent and not reflected, or refused, on three proofs in a row: no longer sent hourly (the deep run tries once a day).
    public const string Damped = "HOURLY_DAMPED";
    // K6: read as unknown: never sent hourly (the deep run sends it as before).
    public const string UnreadableHeld = "HOURLY_UNREADABLE_HELD";
    // K6 too, counted apart (B13-3): the marketplace has no listing of it, so there was nothing to read. A linked variant the whole
    // list did not show (NightlyReadKinds.Missing) or one without a link on the connection (HourlyNotListed). The night has its own
    // rule for the linked one: sent on a first miss, not once two trusted nights in a row did not list it (FullStockReconcileNotListed).
    public const string NotListed = "HOURLY_NOT_LISTED";
    // Saatlik Gölge: what a DIFF cycle would have sent.
    public const string WouldSend = "HOURLY_WOULD_SEND";
    // K7: a breaker stopped the cycle; it would have been sent.
    public const string BreakerHeld = "HOURLY_BREAKER_HELD";
    // A result no cycle sends (the same, a skipped listing, an unknown the send cannot change, a passive offer, ...).
    public const string NotSent = "NOT_SENT";

    public static readonly IReadOnlyList<string> Held = [WaitConfirmation, WaitOrderSync, InFlight, Damped, UnreadableHeld, NotListed, WouldSend, BreakerHeld];

    public static string Label(string code) => code switch
    {
        WaitConfirmation => "Doğrulama bekliyor: pazaryerinde stok panelden az",
        WaitOrderSync => "Sipariş okuması bekleniyor: pazaryerinde stok panelden az",
        InFlight => "Yolda: gönderimi sırada, az önce gönderildi ya da sonucu bekleniyor",
        Damped => "Pazaryeri farklı gösteriyor: üç kez gönderildi, yansımadı ya da reddedildi",
        UnreadableHeld => "Okunamadı: saatlik turda gönderilmez",
        NotListed => "İlanı yok: saatlik turda gönderilmez",
        WouldSend => "Gölge: gönderilirdi",
        BreakerHeld => "Tur durduruldu: gönderilmedi",
        _ => code
    };
}

// Why a cycle sent nothing (K7). The cycle ends at once with this code; it never falls back to a full send.
public static class HourlyBreakers
{
    public const string ReadFailed = "READ_FAILED";
    public const string ReadDeadline = "READ_DEADLINE";
    public const string ListingsDrop = "LISTINGS_DROP";
    public const string LowMatch = "LOW_MATCH";
    // Too many differences: the cycle ends without a send (FullStockReconcileHourly) and nothing waits for an approval (there is
    // none to give). Its read stays trusted, and the next cycle reads and measures again.
    public const string DiffCap = "DIFF_CAP";

    public static bool AwaitingApproval(string? code) => code == DiffCap;

    // A read whose listings a later cycle may compare with and whose differences a later cycle may remember (K2, K5): the
    // read completed and was trusted. A cap stop read well; only its sends were held.
    public static bool ReadTrusted(string? code) => code is null or DiffCap;

    public static string Label(string code) => code switch
    {
        ReadFailed => "Okuma başarısız; tur hiçbir şey göndermedi",
        ReadDeadline => "Okuma süresinde bitmedi; tur hiçbir şey göndermedi",
        ListingsDrop => "Okunan ilan sayısı son okumanın %90'ının altında; tur hiçbir şey göndermedi",
        LowMatch => "Eşleşme oranı düşük; tur hiçbir şey göndermedi",
        DiffCap => "Fark sayısı tavanın üstünde; tur hiçbir şey göndermedi",
        _ => code
    };
}

public enum HourlyStockDirection { None, MarketAbove, MarketBelow, Unknown }

// The facts of one different variant at decision time.
// InFlight: K3. NotReflectedStreak: K5 (HourlyReconcilePolicy.NotReflectedStreak). OrderSyncFresh: an order read of the
// connection started after this read ended and finished (or healthy notifications cover it). OrderActivity: an order,
// cancellation or return of the variant on this connection from OrderActivityMargin before the read on. SeenBefore: the
// previous successful cycle saw the same stock difference (the same panel and marketplace stock). PriceQueued: a price of the variant
// is already in the queue for this connection.
public sealed record HourlyFacts(bool InFlight, int NotReflectedStreak, bool OrderSyncFresh, bool OrderActivity, bool SeenBefore, bool PriceQueued = false);

// One line of the variant in an earlier run whose read was trusted (newest first), or null: that run read the variant
// without a difference (no line).
public sealed record HourlyHistoryLine(string? Outcome, decimal? PanelStock, decimal? MarketStock, decimal? PanelSale, decimal? PanelList, string? SendResult = null);

public static class HourlyReconcilePolicy
{
    // Owner, 20 Dec 2026 ("eski hata sonraki başarıyla düşer"): a scheduled hourly cycle whose trusted read (no breaker, no
    // fallback, the connection's whole list) found no difference closes the nightly open-differences record
    // (FullStockReconcileIssues.CloseByHourlyAsync). What it could not read (Unread) keeps the record open only when a night left
    // that variant open (B13-3, 24 Dec 2026, the night's own rule: before, one size without a listing kept every record open until
    // the night). An unknown the send cannot change (UNREADABLE_NOT_SENDABLE: n11's discounted price, no panel stock record), a
    // skipped listing, a passive offer or a second listing is no open difference, as the nightly count says. It never opens the
    // record or changes its count: only two judged nights in a row open it (FullStockReconcileIssues.RecordAsync).
    public static bool ClearsOpenDiff(NightlyDiffSelection selection) => selection.Choices.All(choice => choice.Kind != NightlyReadKinds.Different);

    // The candidates the read says nothing of: no row, not listed, or an unknown a send could change.
    public static IReadOnlyList<Guid> Unread(NightlyDiffSelection selection) =>
        [.. selection.Choices.Where(choice => choice.Kind is NightlyReadKinds.UnreadableSent or NightlyReadKinds.NoRow or NightlyReadKinds.Missing).Select(choice => choice.VariantId)];

    public const int DampAfter = 3;
    public static readonly TimeSpan InFlightWindow = TimeSpan.FromMinutes(15);
    // How far back a send's unknown result still holds the offer (K3); the 15-minute retry flow settles one sooner.
    public static readonly TimeSpan UnresolvedLookback = TimeSpan.FromHours(24);
    public const int DefaultReadDeadlineMinutes = 10;
    public const int DefaultHepsiburadaReadDeadlineMinutes = 20;
    public const double ListingsKeptShare = 0.9;
    public const int DefaultMaxDiffOffers = 100;
    public const double DefaultMaxDiffShare = 0.02;
    // A small catalog's 2 % is a handful of offers; the cap never goes below this many differences.
    public const int DefaultMinDiffCap = 10;

    public static TimeSpan ReadDeadline(string platformCode, int minutes, int hepsiburadaMinutes) =>
        TimeSpan.FromMinutes(string.Equals(platformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase) ? hepsiburadaMinutes : minutes);

    public static HourlyStockDirection Direction(decimal? panel, decimal? market) =>
        panel is not { } p || market is not { } m ? HourlyStockDirection.Unknown
        : NightlyVerifyPolicy.Equal(MarketplaceComparisonFields.Stock, p, m) ? HourlyStockDirection.None
        : m > p ? HourlyStockDirection.MarketAbove : HourlyStockDirection.MarketBelow;

    // K3: a send of the offer since the window start (the earlier of 15 minutes ago and the read's start), or a last send
    // whose result is not known yet (SUBMITTED or UNKNOWN).
    public static bool InFlight(DateTimeOffset? lastLogAt, string? lastLogResult, DateTimeOffset? offerLastSentAt, DateTimeOffset windowStart) =>
        lastLogAt is { } logged && logged >= windowStart
        || offerLastSentAt is { } sent && sent >= windowStart
        || lastLogResult is PriceStockSendResults.Submitted or PriceStockSendResults.Unknown;

    public static DateTimeOffset InFlightWindowStart(DateTimeOffset now, DateTimeOffset readStartedAt) =>
        now - InFlightWindow < readStartedAt ? now - InFlightWindow : readStartedAt;

    // K2's "order sync fresh": the connection reads orders and an order read that started after this read ENDED has
    // finished, or its order notifications are healthy and have had time to bring every order placed before the read
    // ended. Both run from the read's end: an order placed while a long read (Hepsiburada, minutes) ran may be in what it
    // read, and an order read that began during the read may have missed it.
    public static bool OrderSyncFresh(bool readsOrders, DateTimeOffset readEndedAt, DateTimeOffset? lastAttemptAt, DateTimeOffset? lastSuccessAt, DateTimeOffset now, bool webhookHealthy, bool notificationsPending) =>
        readsOrders && (OrderFreshnessGatePolicy.OrdersReadAfter(readEndedAt, lastAttemptAt, lastSuccessAt)
            || OrderFreshnessGatePolicy.NotificationsCover(readEndedAt, now, webhookHealthy, notificationsPending));

    // How long after its read ends a cycle may hold a raise for the order sync to catch up (K2). The decision used to be
    // taken by the round two minutes after the read was opened, which is always a little under the notification grace from
    // the read's start, and before most order polls: a confirmed raise then waited for a lucky order poll hour after hour
    // (6 Dec 2026, Trendyol QU5101010101). Such a raise is now parked and judged again once the sync caught up, at most
    // this long after the read; everything else of the cycle goes at once as before.
    public static readonly TimeSpan OrderSyncWait = OrderFreshnessGatePolicy.DefaultMaxWait;

    // How recent the connection's last successful order read must be for a raise to be parked for the next one: a connection
    // whose order flow is off, failing or stalled does not wait (its raise waits for the next cycle, with its note).
    public static readonly TimeSpan OrderFlowAliveWindow = TimeSpan.FromMinutes(30);

    public static bool OrderFlowAlive(bool readsOrders, DateTimeOffset? lastSuccessAt, int consecutiveFailures, DateTimeOffset now) =>
        readsOrders && consecutiveFailures == 0 && lastSuccessAt is { } success && now - success <= OrderFlowAliveWindow;

    // When the cycle looks again at an order sync that has not caught up (null: the wait is over, decide now). The first
    // look is when the notification grace from the read's end has passed, the next ones at the gate's recheck pace.
    public static DateTimeOffset? OrderSyncRecheckAt(DateTimeOffset readEndedAt, DateTimeOffset now)
    {
        var until = readEndedAt + OrderSyncWait;
        if (now >= until) return null;
        var graceAt = readEndedAt + OrderFreshnessGatePolicy.WebhookDeliveryGrace;
        var at = graceAt > now ? graceAt : now + OrderFreshnessGatePolicy.RecheckDelay;
        return at < until ? at : until;
    }

    // Whether the stale order sync is the only thing holding a raise back: with it caught up the line would go. Only such a
    // line makes the cycle wait for the order sync (K2's other conditions are not waited for).
    public static bool WaitsOnlyForOrderSync(NightlyDiffChoice choice, decimal? panelStock, decimal? marketStock, HourlyFacts facts) =>
        !facts.OrderSyncFresh && Decide(choice, panelStock, marketStock, facts) == HourlyDecisions.WaitConfirmation
        && Decide(choice, panelStock, marketStock, facts with { OrderSyncFresh = true }) == HourlyDecisions.Send;

    // Why a line waits for confirmation (K2), for its note: every condition that held it back.
    public static string WaitNote(decimal? panelStock, decimal? marketStock, HourlyFacts facts)
    {
        if (Direction(panelStock, marketStock) == HourlyStockDirection.Unknown) return "Stok değeri bilinmiyor; saatlik turda yükseltilmez.";
        var reasons = new List<string>();
        if (!facts.SeenBefore) reasons.Add("fark ilk kez görüldü (bir sonraki turda aynı fark görülürse gönderilir)");
        if (facts.OrderActivity) reasons.Add("okumadan az önce ya da sonra bu bedende sipariş, iptal ya da iade var");
        if (!facts.OrderSyncFresh) reasons.Add("okumadan sonra sipariş okuması tamamlanmadı");
        return reasons.Count == 0 ? "Doğrulama bekliyor." : "Pazaryerinde stok panelden az: " + string.Join("; ", reasons) + ".";
    }

    public const string ParkedNote = "Pazaryerinde stok panelden az; aynı fark önceki turda da görüldü. Okumadan sonraki sipariş okuması bekleniyor, sonra yeniden karar verilecek.";

    // K2's "the same difference": the previous successful cycle read the same panel and marketplace stock for the variant.
    public static bool SeenBefore(HourlyHistoryLine? previous, decimal? panel, decimal? market) =>
        previous is { PanelStock: { } p0, MarketStock: { } m0 } && panel is { } p && market is { } m
        && NightlyVerifyPolicy.Equal(MarketplaceComparisonFields.Stock, p0, p) && NightlyVerifyPolicy.Equal(MarketplaceComparisonFields.Stock, m0, m);

    // K5: how many proofs in a row (newest first) found the value sent for the same panel value not reflected, or the marketplace
    // refusing it (VD8-1: a refused value was sent again every hour). An unclear answer is neither and ends the streak. Once damped, a
    // value stays damped (DampAfter at once): a damped line of the same panel value found before any other judgement keeps it
    // so, however long ago the three proofs were; the deep run's own proofs of it (not reflected) do not end it either. It ends
    // only when a trusted read has no difference for the variant (reflected: no line), a proof finds it closed, or the panel's
    // value changes. A line a stopped cycle held or that waited for a send on its way is passed over, and so is a send that broke
    // down (FAILED: cut off, a failed upload, the stock written without its price): the marketplace did not refuse the value.
    public static int NotReflectedStreak(IEnumerable<HourlyHistoryLine?> newestFirst, decimal? panelStock, decimal? panelSale, decimal? panelList)
    {
        var streak = 0;
        foreach (var line in newestFirst)
        {
            if (line is null || !SamePanel(line, panelStock, panelSale, panelList)) break;
            if (line.Outcome == HourlyDecisions.Damped) return Math.Max(streak, DampAfter);
            if (line.Outcome is HourlyDecisions.BreakerHeld or HourlyDecisions.InFlight) continue;
            if (line.Outcome == NightlyReconcileOutcomes.Rejected && line.SendResult == PriceStockSendResults.Failed) continue;
            if (line.Outcome is not (NightlyReconcileOutcomes.NotReflected or NightlyReconcileOutcomes.Rejected)) break;
            streak++;
        }
        return streak;
    }

    private static bool SamePanel(HourlyHistoryLine line, decimal? stock, decimal? sale, decimal? list) =>
        Same(MarketplaceComparisonFields.Stock, line.PanelStock, stock) && Same(MarketplaceComparisonFields.SalePrice, line.PanelSale, sale) && Same(MarketplaceComparisonFields.ListPrice, line.PanelList, list);

    private static bool Same(string field, decimal? left, decimal? right) =>
        left is null && right is null || left is { } l && right is { } r && NightlyVerifyPolicy.Equal(field, l, r);

    // The decision for one variant of a complete, trusted read (K2, K3, K5, K6), in this order: what no cycle sends stays
    // out; an unknown is never sent hourly; a send on its way is not a difference, and neither is a price alone that
    // is already queued; a value three proofs did not reflect or refused is
    // not sent again; a stock the marketplace shows above the panel's goes now; one below goes only when the order sync is
    // fresh, the variant had no order activity and the previous cycle saw the same difference; a price difference goes.
    // When unsure it waits: a line with a stock below the panel's never goes for its price alone.
    // listTrusted false: the read showed far fewer listings than the last one (LISTINGS_DROP), so a linked variant it did not
    // show is unread, not one without a listing.
    public static string Decide(NightlyDiffChoice choice, decimal? panelStock, decimal? marketStock, HourlyFacts facts, bool listTrusted = true)
    {
        if (choice.Kind == NightlyReadKinds.Missing) return listTrusted ? HourlyDecisions.NotListed : HourlyDecisions.UnreadableHeld;
        if (choice.Kind is NightlyReadKinds.UnreadableSent or NightlyReadKinds.NoRow) return HourlyDecisions.UnreadableHeld;
        if (choice.Kind != NightlyReadKinds.Different) return HourlyDecisions.NotSent;
        if (facts.InFlight || facts.PriceQueued && !choice.StockDiff) return HourlyDecisions.InFlight;
        if (facts.NotReflectedStreak >= DampAfter) return HourlyDecisions.Damped;
        if (!choice.StockDiff) return HourlyDecisions.Send;
        return Direction(panelStock, marketStock) switch
        {
            HourlyStockDirection.MarketAbove => HourlyDecisions.Send,
            HourlyStockDirection.MarketBelow when facts.OrderSyncFresh && !facts.OrderActivity && facts.SeenBefore => HourlyDecisions.Send,
            _ => HourlyDecisions.WaitConfirmation
        };
    }

    // K7, listings: fewer listings than ListingsKeptShare of the last read that completed (null: none to compare with).
    public static bool ListingsDropped(int listingsRead, int? lastListingsRead) =>
        lastListingsRead is > 0 && listingsRead < lastListingsRead.Value * ListingsKeptShare;

    // K7, stock differences (a price difference counts for none, owner 2 Jan 2027): above the cap, the smaller of maxOffers and maxShare of the connection's offers, never below minCap.
    public static int DiffCap(int offers, int maxOffers, double maxShare, int minCap) =>
        Math.Max(minCap, Math.Min(maxOffers, (int)Math.Floor(Math.Max(0, offers) * maxShare)));

    public static bool OverCap(int differences, int offers, int maxOffers, double maxShare, int minCap) => differences > DiffCap(offers, maxOffers, maxShare, minCap);
}

// The cycle in one line ("3.930 okundu, 3.900 aynı, 2 fark, 2 gönderildi, 1 doğrulama bekliyor"). Unknown counts are
// left out (never written as 0).
public static class HourlySummaryText
{
    private static string Tr(int value) => TurkishNumber.Count(value);

    // The problem of a cycle stopped at its cap: what the run says (how many differ, the cap) and what the owner can do. A difference
    // run started by hand has no cap (only an hourly cycle has) and its price guard holds large changes for his approval; a
    // full send would carry the whole store.
    public static string CappedProblem(string? stopped) =>
        $"Saatlik kontrol fark sınırını aştığı için hiçbir şey göndermedi: {stopped ?? "fark sayısı tavanın üstünde."} "
        + "Fark gerçekse Veri Eşitleme › Stok ve Fiyat Kontrolü › Şimdi Çalıştır ile Yalnız Farkı Gönder'i başlatın.";

    public static string Line(string mode, int sent, FullStockReconcileNightlyView cycle)
    {
        var parts = new List<string>();
        if (cycle.ListingsRead is { } read) parts.Add($"{Tr(read)} okundu");
        if (cycle.Same is { } same) parts.Add($"{Tr(same)} aynı");
        if (cycle.Diff is { } diff) parts.Add($"{Tr(diff)} fark ({Tr(cycle.DiffStock ?? 0)} stok / {Tr(cycle.DiffPrice ?? 0)} fiyat)");
        if (mode == FullStockReconcileModes.Shadow) parts.Add($"gönderilirdi {Tr(cycle.WouldSend ?? 0)} (gölge, gönderilmedi)");
        else parts.Add($"{Tr(sent)} gönderildi");
        if (cycle.WaitingConfirmation is > 0) parts.Add($"{Tr(cycle.WaitingConfirmation.Value)} doğrulama bekliyor");
        if (cycle.InFlight is > 0) parts.Add($"{Tr(cycle.InFlight.Value)} yolda");
        if (cycle.Damped is > 0) parts.Add($"{Tr(cycle.Damped.Value)} pazaryeri farklı gösteriyor");
        if (cycle.NotListed is > 0) parts.Add($"{Tr(cycle.NotListed.Value)} ilanı yok");
        if (cycle.UnreadableHeld is > 0) parts.Add($"{Tr(cycle.UnreadableHeld.Value)} okunamadı");
        if (cycle.Breaker is { } breaker) parts.Add(HourlyBreakers.Label(breaker));
        return string.Join(", ", parts);
    }
}
