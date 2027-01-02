using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

// Entegrasyonlar › bağlantı › Pazaryerine Yazma › "Stok ve Fiyat Kontrolü" (owner, 30 Nov 2026: "bir uzlaştırma, kaldığı yere
// bakmadan paneldeki BÜTÜN stokları göndersin"). Beside the incremental reconciliation (STOCK_RECONCILIATION, which sends
// only offers whose stock mark is behind), a full run sends the panel's stock of EVERY eligible offer of a connection,
// whatever its marks say, once per run. It starts only by the owner's hand (Başlat, after a server-computed summary) or
// by the connection's own schedule (Kapalı by default). It goes through the normal pipeline: each round of the
// connection's stock reconciliation queues one PRICE_INVENTORY_SYNC batch of the run (same composer, limits, lanes, quota
// and order-read guard), stock only (PTT AVM with the price it cannot take stock without). Zero-stock offers go first.
// How a nightly run works (plan of 2 Dec 2026, §1 and §5): FULL sends every offer (as all runs do today); SHADOW reads and
// compares first but still sends in full; DIFF sends only what the read found different. A schedule row names its
// connection's mode; a run keeps the mode it started with (a manual start may pick one; FULL is always offered).
public static class FullStockReconcileModes
{
    public const string Full = "FULL";
    public const string Shadow = "SHADOW";
    public const string Diff = "DIFF";

    public static readonly IReadOnlyList<string> All = [Full, Shadow, Diff];

    // A stored or requested mode in its canonical form; null for anything else.
    public static string? Parse(string? mode) => mode?.Trim().ToUpperInvariant() switch
    {
        Full => Full,
        Shadow => Shadow,
        Diff => Diff,
        _ => null
    };

    // PTT AVM's read gives no stock or price per colour and size combination (its value records carry 0), so a DIFF read
    // cannot see a combination's difference and the full nightly send is the only safety net of its partial day sends:
    // a PTT AVM connection runs FULL or SHADOW only (always whole products with their price).
    public const string PttAvmDiffRefused = "PttAVM renk ve beden başına stok ve fiyatı okutmadığı için Yalnız Farkı Gönder kullanılamaz; PttAVM her zaman bütün ürün ve fiyatıyla gönderilir (Tam Gönderim ya da Gölge).";

    public static bool Allowed(string platformCode, string mode) =>
        !(mode == Diff && PlatformProfile.TryOfIgnoreCase(platformCode) is { ReadsStockPerVariant: false });

    // The mode a run of this connection really takes: a DIFF stored before the rule runs as SHADOW on PTT AVM (full send).
    public static string Effective(string platformCode, string mode) => Allowed(platformCode, mode) ? mode : Shadow;

    // The method of a sub-daily schedule's hourly cycles (schedule CycleMode, plan of 5 Dec 2026, S1): SHADOW (sends nothing,
    // the default) or DIFF; null for anything else. The deep run of the day keeps Mode.
    public const string DefaultCycle = Shadow;

    public static string? ParseCycle(string? mode) => Parse(mode) is Shadow or Diff ? Parse(mode) : null;

    public static string CycleLabel(string? mode) => mode == Diff ? "Yalnız Farkı Gönder" : "Gölge (yalnız ölç)";

    public static string Label(string? mode) => mode switch
    {
        Shadow => "Gölge (yalnız ölç)",
        Diff => "Yalnız Farkı Gönder",
        _ => "Tam Gönderim"
    };
}

// The phase of a SHADOW or DIFF run (FullStockReconcileRun.Phase; null for a FULL run).
public static class FullStockReconcilePhases
{
    public const string Read = "READ";
    public const string Send = "SEND";
    public const string VerifyWait = "VERIFY_WAIT";
    public const string Verify = "VERIFY";
    public const string Done = "DONE";
}

// A price the check holds, as its notice names it. Before null: nothing known at the marketplace. List: the list price, not the sale price.
public sealed record FarPriceItem(string Title, string Sku, decimal? Before, decimal Price, bool List);

public static class FullStockReconcilePolicy
{
    public const string Running = "RUNNING";
    public const string Paused = "PAUSED";
    public const string Cancelled = "CANCELLED";
    public const string Completed = "COMPLETED";
    // Finished with offers it could not send (a failed batch): "Eksik Bitti"; Eksikleri Gönder sends exactly those.
    public const string Incomplete = "INCOMPLETE";
    public const string IncompleteTitle = "Stok ve Fiyat Kontrolü Eksik Bitti";
    public static string IncompleteKey(Guid runId) => $"{NoticeKeyPrefix}{runId:N}:incomplete";
    public static string IncompleteMessage(int missing) =>
        $"Stok ve fiyat kontrolü eksik bitti ve {Tr(missing)} teklif gönderilemedi; Eksikleri Gönder ile yalnız onları gönderebilirsiniz.";
    public const string MissingRequestPrefix = "missing:";

    public const string ManualTrigger = "MANUAL";
    public const string ScheduledTrigger = "SCHEDULED";

    public const string Off = "OFF";
    public const string Daily = "DAILY";
    public const string Weekly = "WEEKLY";
    // Sub-daily cycles (plan of 5 Dec 2026, S1): every 1, 2 or 4 hours at the schedule's minute, anchored on its hour. The
    // slot at the schedule's hour is the day's deep run (as DAILY today); every other slot is an hourly cycle
    // (FullStockReconcileCycles.Hourly: read, compare, decide, send the differences only, no proof read of its own).
    public const string Hourly = "HOURLY";
    public const string Every2Hours = "EVERY_2_HOURS";
    public const string Every4Hours = "EVERY_4_HOURS";
    public static readonly IReadOnlyList<string> Frequencies = [Off, Daily, Weekly, Hourly, Every2Hours, Every4Hours];

    public static int? IntervalHours(string? frequency) => frequency switch
    {
        Hourly => 1,
        Every2Hours => 2,
        Every4Hours => 4,
        _ => null
    };

    public static bool SubDaily(string? frequency) => IntervalHours(frequency) is not null;

    // What the schedule runs at while it is on: its own frequency, or what it was closed with; daily when neither is stored.
    public static (string Frequency, string Mode, string? CycleMode) GivenPace(FullStockReconcileSchedule? schedule, string? startsAt = null, string? startsWith = null)
    {
        var mode = FullStockReconcileModes.Parse(schedule?.Mode) ?? FullStockReconcileModes.Full;
        return schedule is null ? (startsAt ?? Daily, mode, startsWith)
            : schedule.Frequency != Off ? (schedule.Frequency, mode, schedule.CycleMode)
            : (schedule.ClosedFrequency ?? Daily, mode, schedule.ClosedCycleMode);
    }

    public const string PaceLockedMessage = "Stok ve Fiyat Kontrolü’nün sıklığını ve yöntemini yazılımın yöneticisi belirler; buradan yalnız açıp kapatabilir, saatini ve gününü değiştirebilirsiniz.";

    // Whether the schedule names a control that reads the marketplace (whether it can start is SkipReason's question): its nightly way reads (not FULL), or its hourly cycles do (never FULL).
    public static bool ReadsBack(string? frequency, string? mode) =>
        SubDaily(frequency) || frequency is not null and not Off && FullStockReconcileModes.Parse(mode) is FullStockReconcileModes.Shadow or FullStockReconcileModes.Diff;

    public const string FrequencyRefused = "Sıklık Kapalı, Saatlik, 2 Saatte Bir, 4 Saatte Bir, Günde Bir ya da Haftada Bir olmalıdır.";
    // Server-side rules of a sub-daily schedule: PTT AVM's read gives no stock, and an hourly cycle reads and sends only the
    // differences, so its own method (CycleMode) is SHADOW or DIFF, never FULL. The deep run keeps Mode as before.
    public const string SubDailyPttAvmRefused = "PttAVM stoğu okutmadığı için saatlik kontrol kullanılamaz; PttAVM günde bir kez, bütün ürün ve fiyatıyla gönderilir.";
    public const string SubDailyFullRefused = "Saatlik Tur Yöntemi Gölge ya da Yalnız Farkı Gönder olmalıdır; saatlik tur tam gönderim yapmaz.";

    // Whether a sub-daily frequency may be stored for this connection with this hourly method (null: yes), checked by the server.
    public static string? SubDailyRefusal(string platformCode, string frequency, string? cycleMode) =>
        !SubDaily(frequency) ? null
        : PlatformProfile.TryOfIgnoreCase(platformCode) is { ReadsStockPerVariant: false } ? SubDailyPttAvmRefused
        : FullStockReconcileModes.ParseCycle(cycleMode) is null ? SubDailyFullRefused
        : null;

    // The day's deep run of a sub-daily schedule: the slot at the schedule's hour (a DAILY or WEEKLY slot always is one).
    public static bool IsDeepSlot(string frequency, int hour, DateTimeOffset slot) =>
        !SubDaily(frequency) || slot.ToOffset(TurkeyClock.Offset).Hour == Math.Clamp(hour, 0, 23);

    // The newest slot that is due or passed within its grace (null: none): a schedule just saved starts none of them. A sub-daily
    // schedule may have two, the day's deep run and the hourly slot after it.
    public static DateTimeOffset? NewestPassedSlot(string frequency, int hour, int dayOfWeek, DateTimeOffset now, int minute = 0)
    {
        DateTimeOffset? newest = null;
        while (DueSlot(frequency, hour, dayOfWeek, newest, now, minute) is { } slot) newest = slot;
        return newest;
    }

    // The jobs of a run: its batches (PRICE_INVENTORY_SYNC) and the rounds it schedules itself (STOCK_RECONCILIATION).
    public const string DedupPrefix = "full-stock-reconcile:";
    public static string BatchDedupKey(Guid runId, int cursor) => $"{DedupPrefix}{runId:N}:batch:{cursor}";
    // A batch's send record is its job's own (FS-2, scan of 2 Dec 2026): a batch built again from the same cursor after a
    // rewind must not find the record an earlier, dead batch left open and pass for one already sent.
    public static string BatchEffectKey(Guid runId, int cursor, Guid jobId) => $"{BatchDedupKey(runId, cursor)}:job:{jobId:N}";
    public const string BatchWithdrawnCode = "FULL_STOCK_BATCH_WITHDRAWN";

    // Why a run ends when its batch was cancelled: the job list's cancel says so; any other cancel (an emergency stop, a
    // connection reset) gives its own summary.
    public static string CancelledBatchReason(string? jobErrorCode, string? jobErrorSummary) =>
        jobErrorCode == "CANCELLED_BY_OPERATOR" ? "Partinin işi İşlem Takibi’nden iptal edildi."
        : string.IsNullOrWhiteSpace(jobErrorSummary) ? "Partinin işi iptal edildi." : $"Partinin işi iptal edildi: {jobErrorSummary.Trim()}";

    // The cursor a batch started at (its key); null for any other key.
    public static int? CursorOfBatchKey(string? key)
    {
        var parts = key?.Split(':');
        return parts is { Length: >= 4 } && key!.StartsWith(DedupPrefix, StringComparison.Ordinal) && parts[^2] == "batch"
            && int.TryParse(parts[^1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var cursor)
            ? cursor : null;
    }
    // Every round has a key of its own; the run holds at most one waiting round (FullStockReconcileRuns.QueueRoundAsync).
    public static string RoundPrefix(Guid runId) => $"{DedupPrefix}{runId:N}:round:";
    public static string RoundDedupKey(Guid runId) => $"{RoundPrefix(runId)}{Guid.CreateVersion7():N}";

    // The correlation id of the jobs the schedule and the watchdog queue for a run: one per run, so a job's detail finds the jobs
    // of its own run. Jobs queued before 24 Dec 2026 carry one fixed id for every run of every connection: it names no run.
    public const string RunCorrelationPrefix = "full-stock-run:";
    public static string RunCorrelation(Guid runId) => $"{RunCorrelationPrefix}{runId:N}";
    public static bool NamesARun(string correlationId) => correlationId.StartsWith(RunCorrelationPrefix, StringComparison.Ordinal);
    public static bool NamesNoRun(string correlationId) => correlationId is "full-stock-schedule" or "full-stock-watchdog";

    // The run a batch's key names; null for any other key.
    public static Guid? RunOfBatchKey(string? key)
    {
        if (CursorOfBatchKey(key) is null) return null;
        var parts = key![DedupPrefix.Length..].Split(':');
        return Guid.TryParseExact(parts[0], "N", out var runId) ? runId : null;
    }

    // The run a round's key names; null for any other key.
    public static Guid? RunOfRoundKey(string? key)
    {
        if (key is null || !key.StartsWith(DedupPrefix, StringComparison.Ordinal)) return null;
        var rest = key[DedupPrefix.Length..];
        var parts = rest.Split(':');
        return parts.Length >= 2 && parts[1] == "round" && Guid.TryParseExact(parts[0], "N", out var runId) ? runId : null;
    }

    // The batch of a round is at most this many offers (PTT AVM: products, each with all its variants). Every marketplace
    // takes 1,000 lines in one request (Trendyol, Hepsiburada, n11, PTT AVM items), Pazarama 3,000; half of it leaves room
    // for the incremental sends of the same connection. Shopify writes variant by variant.
    // The per-platform numbers are in PlatformProfile (Shopify 250: it writes variant by variant against its cost bucket and
    // 250 left the bucket free on the live run of 2 Dec 2026; PTT AVM 200 products, 100 products (1,976 lines) were answered
    // in under a minute on 2 Dec; Pazarama 1,000, a third of its 3,000 items a request, 500 were applied in under two minutes;
    // Trendyol, Hepsiburada and n11 take 1,000 lines a request, half of it). An unknown code takes the half.
    public static int DefaultBatchSize(string platformCode) => PlatformProfile.TryOf(platformCode.ToUpperInvariant())?.ReconcileBatchSize ?? 500;

    // Pace (owner, 2 Dec 2026: "1,30 saat neden, hızlandıramıyor muyuz?" and "Hızlandır bunu, pazaryerine göre biraz daha
    // pay bırakıp güvenli yap"): the next batch is queued once the previous one's answer is recorded, never sooner than the
    // platform's minimum gap after the previous batch and never above its hourly cap. Each platform's pace stays within about
    // 60 % of a documented write limit and 50 % of an assumed one (/marketplace-docs); the order guard (every batch waits for
    // the next order read, every 3 minutes) and the answer usually set the real pace below these bounds. A run that meets a
    // rate-limit answer halves its pace for the rest of the run (PaceHalved).
    public const int DefaultMinGapSeconds = 60;
    public static int DefaultMinGapSecondsFor(string platformCode) => PlatformProfile.TryOf(platformCode.ToUpperInvariant())?.ReconcileMinGapSeconds ?? DefaultMinGapSeconds;
    // The hourly caps are in PlatformProfile. Trendyol 120: documented Inventory & Price Write 350-2000/min, far under 60 % of
    // it. Hepsiburada 60: no documented limit, the code's listing bucket is 100/min (assumed). N11 60: no documented limit, the
    // task bucket is 120/min (assumed). Pazarama 60: documented one price/stock request per 10 s per seller (360/h, code
    // 12.5 s), 60 batches of two requests use a third. PTT AVM 30: no documented limit, product writes are spaced 15 s
    // (240/h, assumed), an eighth. Shopify 20: GraphQL cost bucket, no request limit, well over 40 % left to orders and stock.
    // An unknown code takes 12.
    public static int DefaultMaxBatchesPerHour(string platformCode) => PlatformProfile.TryOf(platformCode.ToUpperInvariant())?.ReconcileMaxBatchesPerHour ?? 12;
    public const string PaceHalvedNote = "Pazaryeri istek sınırı yanıtı verdi; bu çalışmanın hızı yarıya indirildi.";
    // The gap a batch keeps after the previous one: the minimum gap or the hourly cap's spacing, whichever is longer.
    public static TimeSpan BatchGap(int minGapSeconds, int maxBatchesPerHour) =>
        TimeSpan.FromSeconds(Math.Max(minGapSeconds, Math.Ceiling(3600d / Math.Max(1, maxBatchesPerHour))));
    // What a batch takes until two of this run have finished: the automatic send's order guard waits for the next order read
    // (every 3 minutes) and the marketplace's answer is polled after that. An assumption, replaced by the run's own pace.
    public const int AssumedBatchMinutes = 4;
    public static double MinutesPerBatch(TimeSpan gap) => Math.Max(gap.TotalMinutes, AssumedBatchMinutes);

    // A batch whose lines the marketplace refused or left unknown above this share pauses the run (at least MinimumLines).
    public const double DefaultPauseShare = 0.5;
    public const int PauseMinimumLines = 5;

    public static bool Paces(double share, int lines, double threshold) => lines >= PauseMinimumLines && share > threshold;

    public const string Warning = "Paneldeki stok pazaryerine yazılır; panelde 0 olan varyant pazaryerinde de 0 olur ve satıştan düşer.";
    // Owner, 2 Dec 2026: "Stok fiyat bir olsun". Every line carries the price in force with its stock, as the automatic send.
    public const string PriceNote = "Stokla birlikte geçerli fiyat da gönderilir: Özel Fiyat açıksa teklifin kendi fiyatı, değilse paneldeki fiyat. Geçerli fiyatı olmayan teklifin yalnız stoğu gider.";
    public const string PttAvmPriceNote = "Stokla birlikte geçerli fiyat da PttAVM’ye yazılır; PttAVM fiyatı ürün düzeyinde, varyant farklarıyla alır ve ürün bütün varyantlarıyla gider.";
    public const string PazaramaPriceNote = "Stokla birlikte geçerli fiyat da gönderilir; Pazarama’nın elindeki fiyatla aynı olan fiyat, Pazarama aynısını reddettiği için gönderilmez.";
    public static string PriceNoteFor(string platformCode) => platformCode.ToUpperInvariant() switch
    {
        PlatformCodes.PttAvm => PttAvmPriceNote,
        PlatformCodes.Pazarama => PazaramaPriceNote,
        _ => PriceNote
    };

    // Above these a product file's price changes wait for a second look (ProductTransferPriceGuard) and late offers read the store's own
    // prices first (LateOfferPrices). The stock and price check judges each price alone (AbsurdPrice).
    public const int DefaultScheduledPriceChangeLimit = 50;
    public const double DefaultScheduledPriceChangeMaxShare = 0.30;
    // A run keeps the mode it was started with (2 Dec 2026): runs before that day are stock only to their end.
    public const string StockOnlyMode = "STOCK";
    public const string StockPriceMode = "STOCK_PRICE";
    // Why a run holds a price: it is far off the marketplace's (PRICE_GUARD, AbsurdPrice; before 2 Jan 2027 one change beyond the bound
    // held every price of the run). FIRST_PRICE stands only
    // on runs before 28 Dec 2026, which held a first-ever price; one goes as any other price since.
    public const string FirstPriceHeld = "FIRST_PRICE";
    public const string GuardHeld = "PRICE_GUARD";
    // A notice once per unchanged set (a changed set notifies again), not once per run.
    public static string HeldSetKey(Guid connectionId, string kind, IEnumerable<Guid> variantIds) =>
        HeldSetKey(connectionId, kind, variantIds.Order().Select(id => id.ToString("N")));
    public static string HeldSetKey(Guid connectionId, string kind, IEnumerable<string> ordered)
    {
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join(",", ordered))))[..16];
        return $"{HeldSetKeyPrefix(connectionId, kind)}{hash}";
    }
    public static string HeldSetKeyPrefix(Guid connectionId, string kind) => $"{NoticeKeyPrefix}{connectionId:N}:{kind}:";
    // Variants two trusted nights in a row did not list (owner, 25 Dec 2026): one notice per set (HeldSetKey with this kind).
    public const string NotListedKeyKind = "not-listed";
    public const string NotListedTitle = "Pazaryerinde Bulunamayan Seçenekler";
    // withheld: false on PTT AVM, whose products go whole.
    public static string NotListedMessage(string store, int count, bool withheld) =>
        $"{store} mağazasında, pazaryerinin listesinde iki gece üst üste bulunamayan {Tr(count)} seçenek var; "
        + (withheld ? "gece kontrolü bunlara stok ve fiyat göndermiyor. " : "PttAVM ürünü bütün aldığı için gönderim sürüyor. ")
        + "Hangileri olduğunu Stok ve Fiyat Kontrolü penceresinde görebilir, ürünlere pazaryerinin kendi panelinde bakabilirsiniz.";
    // Owner, 2 Jan 2027: the check sends a price difference by itself, however many; only an absurd one waits for him. The price compared
    // with: what the run's read saw the marketplace ask, else the last one it confirmed.
    public static decimal? PriceBefore(decimal? seen, decimal? confirmed) => seen is > 0 ? seen : confirmed;
    // Absurd: no price at all, one below half or above twice what it is compared with (the measure of a new store's first send), or a
    // comparison with a price of zero. Nothing to compare with (a first-ever price) is not absurd.
    public static bool AbsurdPrice(decimal? before, decimal price) => price <= 0 || before is <= 0 || FirstSendPolicy.FarOff(before, price);
    public const string PriceGuardTitle = "Fiyat Farkı Çok Büyük, Kontrol Edin";
    // The products with both prices, the first few by name. ptt: PTT AVM takes no stock without its price, so nothing of theirs went.
    // Only the check holds the price: a stock change of the variant is sent with the price in force (owner, 18 Nov 2026), so the notice says so.
    public static string PriceGuardMessage(string store, int count, IReadOnlyList<FarPriceItem> items, bool ptt)
    {
        var lines = items.Select(item => $"{(item.Title.Length > 0 ? item.Title : item.Sku)}{(item.Title.Length > 0 && item.Sku.Length > 0 ? $" ({item.Sku})" : "")}: "
            + $"{(item.List ? "liste fiyatı " : "")}pazaryerinde {(item.Before is { } before ? $"{TurkishNumber.Amount(before)} TL" : "yok")}, panelde {TurkishNumber.Amount(item.Price)} TL").ToList();
        if (count > items.Count) lines.Add($"ve {Tr(count - items.Count)} seçenek daha");
        return $"{store} mağazasında {Tr(count)} seçeneğin panel fiyatı pazaryerindekinin yarısından az ya da iki katından çok. "
            + (ptt ? "Kontrol bu ürünleri göndermedi, ötekiler gitti. Ürünün stoğu değişince panel fiyatıyla birlikte gidebilir. "
                : "Kontrol bu fiyatları göndermedi; stoklar ve öteki fiyatlar gitti. Seçeneğin stoğu değişince (örneğin bir satışta) panel fiyatı da gidebilir. ")
            + string.Join("; ", lines) + ". Fiyat yanlışsa beklemeden panelde düzeltin; doğruysa ürünü Platformlarda Güncelle ile gönderin.";
    }
    public static bool PriceGuardTrips(int changes, double largestShare, int limit, double maxShare) => changes > limit || largestShare > maxShare;

    public const string AlreadyRunningCode = "FULL_STOCK_RECONCILE_RUNNING";
    public const string AlreadyRunningMessage = "Bu bağlantıda süren bir stok ve fiyat kontrolü var; yenisini o bitince ya da durdurulunca başlatın.";
    public const string NothingToSendCode = "FULL_STOCK_RECONCILE_NOTHING_TO_SEND";

    private static string Tr(int value) => TurkishNumber.Count(value);

    public static string ConfirmText(int offers, int zero, int priceChanges = 0) =>
        $"Gönder: {Tr(offers)} teklif, {Tr(zero)} tanesi 0 stok{(priceChanges > 0 ? $", {Tr(priceChanges)} fiyat değişiyor" : "")}";

    // Owner, 2 Dec 2026: "Panel doğru". The confirm button says plainly where prices go: up or down to the panel's price, and
    // how many go for the first time.
    public static string ConfirmText(int offers, int zero, int up, int down, int firstEver)
    {
        var parts = new List<string>();
        if (up > 0) parts.Add($"{Tr(up)} teklifin fiyatı panel fiyatına çıkacak");
        if (down > 0) parts.Add($"{Tr(down)} teklifin fiyatı panel fiyatına inecek");
        if (firstEver > 0) parts.Add($"ilk kez gönderilecek: {Tr(firstEver)}");
        return $"Gönder: {Tr(offers)} teklif, {Tr(zero)} tanesi 0 stok{(parts.Count > 0 ? "; " + string.Join(", ", parts) : "")}";
    }

    // Minutes a run of so many units (offers; PTT AVM products) takes at the assumed pace per batch.
    public static int ExpectedMinutes(int units, int batchSize, double minutesPerBatch) => units <= 0 ? 0 : (int)Math.Ceiling(Math.Ceiling(units / (double)Math.Max(1, batchSize)) * minutesPerBatch);

    // Kalan Süre: once two batches of the run have finished, from the run's own pace (units done over the time it has run);
    // before that at the assumed pace per batch.
    public static int RemainingMinutes(int unitCount, int completedUnits, int batchSize, TimeSpan elapsed, double minutesPerBatch)
    {
        var left = Math.Max(0, unitCount - completedUnits);
        if (left == 0) return 0;
        if (completedUnits >= 2 * Math.Max(1, batchSize) && elapsed > TimeSpan.Zero)
            return (int)Math.Ceiling(left * elapsed.TotalMinutes / completedUnits);
        return ExpectedMinutes(left, batchSize, minutesPerBatch);
    }

    // The schedule's slot that is due now, in Istanbul time (UTC+3 all year, no daylight saving): the day's (or the week day's)
    // hour and minute, once. Null: nothing due.
    public static DateTimeOffset? DueSlot(string frequency, int hour, int dayOfWeek, DateTimeOffset? lastStartedAt, DateTimeOffset now, int minute = 0)
    {
        if (IntervalHours(frequency) is { } every) return DueSubDailySlot(every, hour, lastStartedAt, now, minute);
        if (frequency is not (Daily or Weekly)) return null;
        var local = now.ToOffset(TurkeyClock.Offset);
        var slot = new DateTimeOffset(local.Year, local.Month, local.Day, Math.Clamp(hour, 0, 23), Math.Clamp(minute, 0, 59), 0, TurkeyClock.Offset);
        if (frequency == Weekly)
        {
            var back = ((int)local.DayOfWeek - Math.Clamp(dayOfWeek, 0, 6) + 7) % 7;
            slot = slot.AddDays(-back);
        }
        if (slot > local) slot = slot.AddDays(frequency == Weekly ? -7 : -1);
        // A slot missed by more than the grace (the worker was down, a deploy) is not started late: it waits for the next one.
        if (local - slot > SlotGrace) return null;
        return lastStartedAt is { } last && last >= slot ? null : slot.ToUniversalTime();
    }

    // A sub-daily slot: every `every` hours at the minute, the hours counted from the schedule's hour (Istanbul). A slot missed
    // by more than half its interval (at most SlotGrace) is not started late; the next one comes instead.
    private static DateTimeOffset? DueSubDailySlot(int every, int hour, DateTimeOffset? lastStartedAt, DateTimeOffset now, int minute)
    {
        var local = now.ToOffset(TurkeyClock.Offset);
        // The day's deep run (the slot at the schedule's hour) keeps the daily grace, also past a later hourly slot (L31-6: in an
        // hourly schedule the next slot took its place after an hour): a worker down at that hour still starts it.
        var deep = new DateTimeOffset(local.Year, local.Month, local.Day, Math.Clamp(hour, 0, 23), Math.Clamp(minute, 0, 59), 0, TurkeyClock.Offset);
        if (deep > local) deep = deep.AddDays(-1);
        if (local - deep <= SlotGrace && !(lastStartedAt >= deep)) return deep.ToUniversalTime();
        var anchor = Math.Clamp(hour, 0, 23) % every;
        var slot = new DateTimeOffset(local.Year, local.Month, local.Day, local.Hour, Math.Clamp(minute, 0, 59), 0, TurkeyClock.Offset);
        slot = slot.AddHours(-(((local.Hour - anchor) % every + every) % every));
        if (slot > local) slot = slot.AddHours(-every);
        if (local - slot > TimeSpan.FromMinutes(Math.Min(SlotGrace.TotalMinutes, every * 30))) return null;
        return lastStartedAt is { } last && last >= slot ? null : slot.ToUniversalTime();
    }

    // Owner decision of 2 Dec 2026 ("Tam uzlaştırmayı buraya ekle, günde 1 kere her platform göndersin"): every marketplace
    // connection runs daily by default, staggered in the quiet hours before the nightly listing check (03:00-06:00 Istanbul)
    // and clear of the backups (23:59 and 05:30 Istanbul). The hour stays editable.
    public static readonly TimeSpan SlotGrace = TimeSpan.FromHours(2);
    public static (int Hour, int Minute) DefaultTime(string platformCode) =>
        PlatformProfile.TryOf(platformCode.ToUpperInvariant()) is { } profile ? (profile.ReconcileStartHour, profile.ReconcileStartMinute) : (1, 10);
    public const string DefaultedAuditAction = "FULL_STOCK_SCHEDULE_DEFAULTED";
    public const string SkippedOpenRunReason = "Bu bağlantıda süren ya da duraklatılmış bir stok ve fiyat kontrolü vardı; zamanlanmış çalışma atlandı.";
    // A schedule whose start failed in the sweep: this and the error's type.
    public const string StartFailedPrefix = "Başlatılamadı: ";
    public const string SkippedNothingReason = "Gönderilecek bağlı teklif yoktu.";
    // Hourly checking (plan of 5 Dec 2026, S1): the deep run never waits behind an hourly cycle for long; a stuck cycle ends;
    // a cycle does not start on a full read quota (K8).
    public const string HourlyClosedForDeepRun = "Günün derin kontrolü başladığı için bu saatlik tur kapatıldı.";
    public static string HourlyStuckReason(bool paused, int minutes) =>
        $"Saatlik tur {minutes} dakikadır {(paused ? "duraklatılmış bekliyordu" : "bitmedi")}; sonraki turlar sürsün diye kapatıldı.";
    public const string SkippedQuotaReason = "Pazaryerinin okuma kotası şu an dolu; saatlik tur atlandı, sonraki turda yeniden denenir.";

    public const string NoticeKeyPrefix = JobFailureAlertPolicy.KeyPrefix + "fullstock:";
    public static string DoneKey(Guid runId) => $"{NoticeKeyPrefix}{runId:N}:done";
    public static string PausedKey(Guid runId, int cursor) => $"{NoticeKeyPrefix}{runId:N}:paused:{cursor}";
    public static string CancelledKey(Guid runId) => $"{NoticeKeyPrefix}{runId:N}:cancelled";
    public const string CancelledTitle = "Stok ve Fiyat Kontrolü İptal Edildi";
    public const string StoppedReason = "Sizin tarafınızdan durduruldu.";
    public const string EndedReason = "Sizin tarafınızdan bitirildi.";
    public const string AlreadyPausedCode = "FULL_STOCK_RECONCILE_ALREADY_PAUSED";
    public const string AlreadyPausedMessage = "Kontrol zaten duraklatılmış; Devam Et ile sürdürün ya da Çalışmayı Bitir ile sonlandırın.";

    public static string CancelledMessage(string reason, int sent, int left) =>
        $"Stok ve fiyat kontrolü iptal edildi (neden: {reason.TrimEnd('.')}); {Tr(sent)} teklif gönderildi, {Tr(left)} teklif kaldı ve yeniden göndermek için yeni bir kontrol başlatmanız gerekiyor.";

    public const string DoneTitle = "Stok ve Fiyat Kontrolü Tamamlandı";
    public const string PausedTitle = "Stok ve Fiyat Kontrolü Duraklatıldı";

    public static string DoneMessage(int sent, int applied, int rejected, int unknown) =>
        $"Stok ve fiyat kontrolü bitti ve {Tr(sent)} teklifin stoğu ve fiyatı gönderildi: {Tr(applied)} uygulandı, {Tr(rejected)} reddedildi, {Tr(unknown)} belirsiz.";

    public static string PausedMessage(int lines, int refused) =>
        $"Stok ve fiyat kontrolü duraklatıldı; son partideki {lines} satırın {refused} tanesi reddedildi ya da sonucu belirsiz kaldı; nedenleri İşlem Takibi’nde, uygunsa Devam Et ile sürdürün.";
}

// Mode: how a manual start works (FullStockReconcileModes); null is FULL.
public sealed record FullStockReconcileRequest(IReadOnlyList<Guid>? ConnectionIds, string? Mode = null);

// Mode: the nightly run's way (FullStockReconcileModes); null keeps the stored one.
// CycleMode: the hourly cycles' method of a sub-daily frequency (SHADOW or DIFF; null keeps the stored one, SHADOW when none).
public sealed record FullStockReconcileScheduleCommand(string Frequency, int Hour, int DayOfWeek, int Minute = 0, string? Mode = null, string? CycleMode = null);

public sealed record FullStockReconcileExclusion(string Reason, int Count);

// One marketplace of the confirmation. Units: offers (PTT AVM: products) the run walks; ExpectedMinutes at the round pace.
public sealed record FullStockReconcileConnectionSummary(
    Guid ConnectionId,
    string PlatformCode,
    string DisplayName,
    bool Eligible,
    string? SkipReason,
    int ToSend,
    int Zero,
    int Positive,
    int NeverSent,
    int Units,
    int BatchSize,
    int ExpectedMinutes,
    string PriceNote,
    IReadOnlyList<FullStockReconcileExclusion> Excluded,
    Guid? ActiveRunId,
    // The prices the plan sends against the price the marketplace last confirmed: how many change (up, down), how many have
    // no known marketplace price, the sum of the absolute changes, the largest one and its share of the old price.
    int PriceChanges = 0,
    int PriceUp = 0,
    int PriceDown = 0,
    int PriceUnknown = 0,
    decimal PriceChangeTotal = 0,
    decimal PriceChangeLargest = 0,
    double PriceChangeLargestShare = 0);

// Eksikleri Gönder (review of 2 Dec 2026): the summary of the missing offers before anything goes; HeldPrices: of a
// scheduled run with prices, the offers whose price stays held (stock only) unless the owner sends them too.
// PreviouslyRefused: of the missing offers, those refused, failed or left unknown before (they go again), with their last
// codes counted (Refusals), so the owner sees a lasting refusal before sending it again.
public sealed record FullStockReconcileMissingPreview(FullStockReconcilePreview Preview, string PriceMode, bool ScheduledOrigin, int HeldPrices, int PreviouslyRefused = 0, IReadOnlyList<FullStockReconcileExclusion>? Refusals = null);

public sealed record FullStockReconcileMissingCommand(bool SendHeldPrices = false);

public sealed record FullStockReconcilePreview(string Warning, int ToSend, int Zero, string ConfirmText, IReadOnlyList<FullStockReconcileConnectionSummary> Connections);

public sealed record FullStockReconcileRunView(
    Guid Id,
    Guid ConnectionId,
    string Status,
    string Trigger,
    int Planned,
    int Zero,
    int NeverSent,
    int Units,
    int Processed,
    int Sent,
    int Applied,
    int Rejected,
    int Unknown,
    int Skipped,
    int RemainingMinutes,
    string? PauseReason,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    // STOCK or STOCK_PRICE, kept from the start; prices the run holds and why (FIRST_PRICE, PRICE_GUARD).
    string PriceMode = FullStockReconcilePolicy.StockOnlyMode,
    int PriceHeld = 0,
    string? PriceHeldReason = null,
    // The run met a rate-limit answer and runs at half its pace (FullStockReconcilePolicy.PaceHalvedNote).
    bool PaceHalved = false,
    // Offers never sent (Eksik Bitti) and the run started to send them (Eksikleri Gönder).
    int Missing = 0,
    Guid? RecoveryRunId = null,
    // FULL, SHADOW or DIFF, kept from the start; the read, the proof and their counts of a SHADOW or DIFF run (null: FULL).
    string Mode = FullStockReconcileModes.Full,
    FullStockReconcileNightlyView? Nightly = null);

// One outcome of a nightly run's lines (NightlyReconcileOutcomes): its code, label, kind (CLOSED, OPEN, HELD, NOT_PROVEN,
// TRANSIENT, NOT_SENDABLE) and count.
public sealed record FullStockReconcileOutcomeCount(string Code, string Label, string Kind, int Count);

// The read and the proof of a SHADOW or DIFF run (plan of 2 Dec 2026, §6.1). Phase: READ, SEND, VERIFY_WAIT, VERIFY, DONE.
// The counts are null until computed (the read's after its plan, the proof's at the end). FallbackReason: why the run sent in
// full instead (a read that failed, was cut, ran past its deadline or matched too little). ReadPages/ReadListings: the read
// under way. MissedByDiff (SHADOW): planned offers DIFF would not have sent whose value the full send changed (A3: must be 0).
public sealed record FullStockReconcileNightlyView(
    string? Phase,
    DateTimeOffset? PhaseChangedAt,
    DateTimeOffset? VerifyDueAt,
    int VerifyAttempts,
    string? FallbackReason,
    int? ListingsRead,
    int? Same,
    int? Diff,
    int? DiffStock,
    int? DiffPrice,
    int? UnreadableSent,
    int? UnreadableNotSendable,
    int? WouldSend,
    int? Closed,
    int? OpenDiff,
    int? HeldPriceDiff,
    int? NotProven,
    int? MissedByDiff,
    IReadOnlyList<FullStockReconcileOutcomeCount> Outcomes,
    int? ReadPages = null,
    int? ReadListings = null,
    // SHADOW: how many planned offers were outside the difference set (MissedByDiff counts those the full send changed).
    int? OutsideDiff = null,
    // The night in one line (NightlySummaryText.Line), once the run reached its end.
    string? Line = null,
    // The lines that really did not close (NightlyReconcileOutcomes.CountsAsProblem; the problem record's count), and whether
    // the proof read judged the night (false: it failed or the run was ended in its proof).
    int? ProblemCount = null,
    bool Proven = true,
    // An hourly cycle (FullStockReconcileCycles.Hourly; null: the day's deep run, as before) and its figures: why it sent
    // nothing (Breaker, HourlyBreakers; AwaitingApproval when the differences were above the cap), the differences it held
    // back (K2 waiting for confirmation, K3 a send on its way, K5 damped, K6 unreadable or, apart, without a listing: never sent
    // hourly; NotListed null: a cycle from before the two were told apart, its UnreadableHeld holds both).
    string? Cycle = null,
    string? Breaker = null,
    string? BreakerLabel = null,
    bool AwaitingApproval = false,
    int? WaitingConfirmation = null,
    int? InFlight = null,
    int? Damped = null,
    int? UnreadableHeld = null,
    int? NotListed = null,
    // Variants two trusted nights in a row did not list on the marketplace (sent nothing; on PTT AVM their product still goes whole).
    int? MissingConfirmed = null);

// A3's gate for one connection from its last SHADOW nights (NightlyGatePolicy): the panel warns before DIFF while not Ready.
public sealed record FullStockReconcileShadowGate(int Nights, int MissedByDiff, double UnreadableShare, int Fallbacks, bool Ready, IReadOnlyList<string> Reasons);

// LastSkipReason: why the last due slot started nothing (a run still open, nothing to send, the connection not eligible).
// Mode: the nightly run's way (FullStockReconcileModes). ClosedFrequency, ClosedCycleMode: what a closed schedule was closed with.
public sealed record FullStockReconcileScheduleView(string Frequency, int Hour, int DayOfWeek, DateTimeOffset? LastStartedAt, long Version,
    int Minute = 0, DateTimeOffset? LastSkippedAt = null, string? LastSkipReason = null, string Mode = FullStockReconcileModes.Full,
    string? CycleMode = null, string? ClosedFrequency = null, string? ClosedCycleMode = null);

public sealed record FullStockReconcileConnectionView(
    Guid ConnectionId,
    string PlatformCode,
    string DisplayName,
    bool AutomaticWritesOpen,
    FullStockReconcileScheduleView Schedule,
    FullStockReconcileRunView? Run,
    // The last run that finished (COMPLETED), for the flow row's "Son Başarılı".
    DateTimeOffset? LastCompletedAt = null,
    // The connection's last SHADOW or DIFF run that reached its end (its summary, when the latest run is another one) and
    // A3's gate over its last SHADOW nights.
    FullStockReconcileRunView? LastNightly = null,
    FullStockReconcileShadowGate? Gate = null,
    // The open problem record "Gece Kontrolünde Kapanmayan Fark" of the connection: its count (0: none open).
    int OpenDiffProblem = 0);

public sealed record FullStockReconcileStarted(IReadOnlyList<FullStockReconcileRunView> Runs, IReadOnlyList<FullStockReconcileExclusion> Skipped, bool Replayed);

// The morning summary of one connection (phase A4): its nightly way, whether DIFF may be chosen there (PTT AVM: FULL or
// SHADOW only), its last nightly run that reached its end with the summary line, and A3's gate (computed in one place).
// OpenDiffProblem: the open problem record's count (the one Sorunlar shows; 0: none open).
public sealed record FullStockReconcileNightlySummary(Guid ConnectionId, string PlatformCode, string DisplayName, string Mode, bool DiffAllowed,
    string? DiffRefusedReason, FullStockReconcileRunView? LastRun, string? Line, FullStockReconcileShadowGate Gate, int OpenDiffProblem = 0);

// One line of a nightly run (full_stock_reconcile_lines) as the window lists it: the variant, what the read saw, what was sent
// and what the proof read found, with the outcome in words.
public sealed record FullStockReconcileLineView(Guid VariantId, string? Sku, string? ModelCode, string? ReadOutcome, IReadOnlyList<string> DiffFields, string? Outcome, string? OutcomeLabel, string? OutcomeKind, string? Note,
    decimal? PanelStock, decimal? MarketStock, decimal? SentQuantity, decimal? VerifyStock, decimal? PanelSale, decimal? MarketSale, decimal? SentSale, decimal? VerifySale,
    // The line really did not close (NightlyReconcileOutcomes.CountsAsProblem: the problem record counts it).
    bool Problem = false);

public interface IFullStockReconcileService
{
    Task<ServiceResult<IReadOnlyList<FullStockReconcileConnectionView>>> OverviewAsync(Guid tenantId, Guid? connectionId, CancellationToken cancellationToken);
    Task<ServiceResult<FullStockReconcilePreview>> PreviewAsync(Guid tenantId, FullStockReconcileRequest request, CancellationToken cancellationToken);
    Task<ServiceResult<JobExportFile>> ExportPreviewAsync(Guid tenantId, FullStockReconcileRequest request, CancellationToken cancellationToken);
    Task<ServiceResult<FullStockReconcileStarted>> StartAsync(Guid tenantId, Guid? actorUserId, FullStockReconcileRequest request, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<FullStockReconcileRunView>> StopAsync(Guid tenantId, Guid? actorUserId, Guid runId, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<FullStockReconcileRunView>> SendMissingAsync(Guid tenantId, Guid? actorUserId, Guid runId, FullStockReconcileMissingCommand command, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<FullStockReconcileMissingPreview>> MissingPreviewAsync(Guid tenantId, Guid runId, CancellationToken cancellationToken);
    Task<ServiceResult<FullStockReconcilePreview>> ResumePreviewAsync(Guid tenantId, Guid runId, CancellationToken cancellationToken);
    Task<ServiceResult<FullStockReconcileRunView>> EndAsync(Guid tenantId, Guid? actorUserId, Guid runId, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<FullStockReconcileRunView>> ResumeAsync(Guid tenantId, Guid? actorUserId, Guid runId, string correlationId, CancellationToken cancellationToken);
    Task<IReadOnlyList<FullStockReconcileNightlySummary>> NightlyAsync(Guid tenantId, CancellationToken cancellationToken);
    // openOnly: the lines that did not close or were not proven (the problem record's list).
    Task<ServiceResult<IReadOnlyList<FullStockReconcileLineView>>> LinesAsync(Guid tenantId, Guid runId, bool openOnly, CancellationToken cancellationToken);
    Task<ServiceResult<FullStockReconcileScheduleView>> SetScheduleAsync(Guid tenantId, Guid? actorUserId, Guid connectionId, FullStockReconcileScheduleCommand command, CancellationToken cancellationToken);
}
