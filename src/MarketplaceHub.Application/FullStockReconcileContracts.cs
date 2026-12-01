namespace MarketplaceHub.Application;

// Entegrasyonlar › bağlantı › Pazaryerine Yazma › "Tam Stok Uzlaştırma" (owner, 30 Nov 2026: "bir uzlaştırma, kaldığı yere
// bakmadan paneldeki BÜTÜN stokları göndersin"). Beside the incremental reconciliation (STOCK_RECONCILIATION, which sends
// only offers whose stock mark is behind), a full run sends the panel's stock of EVERY eligible offer of a connection,
// whatever its marks say, once per run. It starts only by the owner's hand (Başlat, after a server-computed summary) or
// by the connection's own schedule (Kapalı by default). It goes through the normal pipeline: each round of the
// connection's stock reconciliation queues one PRICE_INVENTORY_SYNC batch of the run (same composer, limits, lanes, quota
// and order-read guard), stock only (PTT AVM with the price it cannot take stock without). Zero-stock offers go first.
public static class FullStockReconcilePolicy
{
    public const string Running = "RUNNING";
    public const string Paused = "PAUSED";
    public const string Cancelled = "CANCELLED";
    public const string Completed = "COMPLETED";

    public const string ManualTrigger = "MANUAL";
    public const string ScheduledTrigger = "SCHEDULED";

    public const string Off = "OFF";
    public const string Daily = "DAILY";
    public const string Weekly = "WEEKLY";
    public static readonly IReadOnlyList<string> Frequencies = [Off, Daily, Weekly];

    // The jobs of a run: its batches (PRICE_INVENTORY_SYNC) and the rounds it schedules itself (STOCK_RECONCILIATION).
    public const string DedupPrefix = "full-stock-reconcile:";
    public static string BatchDedupKey(Guid runId, int cursor) => $"{DedupPrefix}{runId:N}:batch:{cursor}";
    public const string BatchWithdrawnCode = "FULL_STOCK_BATCH_WITHDRAWN";

    // The cursor a batch started at (its key); null for any other key.
    public static int? CursorOfBatchKey(string? key)
    {
        var parts = key?.Split(':');
        return parts is { Length: >= 4 } && key!.StartsWith(DedupPrefix, StringComparison.Ordinal) && parts[^2] == "batch" && int.TryParse(parts[^1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var cursor) ? cursor : null;
    }
    // Every round has a key of its own; the run holds at most one waiting round (FullStockReconcileRuns.QueueRoundAsync).
    public static string RoundPrefix(Guid runId) => $"{DedupPrefix}{runId:N}:round:";
    public static string RoundDedupKey(Guid runId) => $"{RoundPrefix(runId)}{Guid.CreateVersion7():N}";

    // The run a round's key names; null for any other key.
    public static Guid? RunOfRoundKey(string? key)
    {
        if (key is null || !key.StartsWith(DedupPrefix, StringComparison.Ordinal)) return null;
        var rest = key[DedupPrefix.Length..];
        var parts = rest.Split(':');
        return parts.Length >= 2 && parts[1] == "round" && Guid.TryParseExact(parts[0], "N", out var runId) ? runId : null;
    }

    // One round every PaceMinutes; the batch of a round is at most this many offers (PTT AVM: products, each with all its
    // variants). Every marketplace takes 1,000 lines in one request (Trendyol, Hepsiburada, n11, PTT AVM items), Pazarama
    // 3,000; half of it leaves room for the incremental sends of the same connection. Shopify writes variant by variant.
    public const int DefaultPaceMinutes = 15;
    public static int DefaultBatchSize(string platformCode) => platformCode.ToUpperInvariant() switch
    {
        "SHOPIFY" => 250,
        "PTTAVM" => 100,
        _ => 500
    };

    // A batch whose lines the marketplace refused or left unknown above this share pauses the run (at least MinimumLines).
    public const double DefaultPauseShare = 0.5;
    public const int PauseMinimumLines = 5;

    public static bool Paces(double share, int lines, double threshold) => lines >= PauseMinimumLines && share > threshold;

    public const string Warning = "Paneldeki stok pazaryerine yazılır; panelde 0 olan varyant pazaryerinde de 0 olur ve satıştan düşer.";
    public const string PriceNote = "Fiyatlar değişmez; yalnız stok gönderilir.";
    public const string PttAvmPriceNote = "PttAVM stoğu fiyatsız almaz: stokla birlikte paneldeki geçerli fiyat da PttAVM’ye yazılır; PttAVM ürünü bütün varyantlarıyla gider.";

    public const string AlreadyRunningCode = "FULL_STOCK_RECONCILE_RUNNING";
    public const string AlreadyRunningMessage = "Bu bağlantıda süren bir tam stok uzlaştırması var; yenisini o bitince ya da durdurulunca başlatın.";
    public const string NothingToSendCode = "FULL_STOCK_RECONCILE_NOTHING_TO_SEND";

    private static string Tr(int value) => value.ToString("N0", System.Globalization.CultureInfo.GetCultureInfo("tr-TR"));

    public static string ConfirmText(int offers, int zero) => $"Gönder: {Tr(offers)} teklif, {Tr(zero)} tanesi 0";

    // Minutes a run of so many units (offers; PTT AVM products) takes at the round pace.
    public static int ExpectedMinutes(int units, int batchSize, int paceMinutes) => units <= 0 ? 0 : (int)Math.Ceiling(units / (double)Math.Max(1, batchSize)) * paceMinutes;

    // The schedule's slot that is due now, in Istanbul time: the day's (or the week day's) hour, once. Null: nothing due.
    public static DateTimeOffset? DueSlot(string frequency, int hour, int dayOfWeek, DateTimeOffset? lastStartedAt, DateTimeOffset now)
    {
        if (frequency is not (Daily or Weekly)) return null;
        var local = now.ToOffset(TurkeyClock.Offset);
        var slot = new DateTimeOffset(local.Year, local.Month, local.Day, Math.Clamp(hour, 0, 23), 0, 0, TurkeyClock.Offset);
        if (frequency == Weekly)
        {
            var back = ((int)local.DayOfWeek - Math.Clamp(dayOfWeek, 0, 6) + 7) % 7;
            slot = slot.AddDays(-back);
        }
        if (slot > local) slot = slot.AddDays(frequency == Weekly ? -7 : -1);
        // A slot missed by more than a day (the worker was down) is not started late.
        if (local - slot > TimeSpan.FromHours(frequency == Weekly ? 24 : 12)) return null;
        return lastStartedAt is { } last && last >= slot ? null : slot.ToUniversalTime();
    }

    public const string NoticeKeyPrefix = JobFailureAlertPolicy.KeyPrefix + "fullstock:";
    public static string DoneKey(Guid runId) => $"{NoticeKeyPrefix}{runId:N}:done";
    public static string PausedKey(Guid runId, int cursor) => $"{NoticeKeyPrefix}{runId:N}:paused:{cursor}";
    public static string CancelledKey(Guid runId) => $"{NoticeKeyPrefix}{runId:N}:cancelled";
    public const string CancelledTitle = "Tam Stok Uzlaştırma İptal Edildi";
    public const string StoppedReason = "Sizin tarafınızdan durduruldu.";
    public const string EndedReason = "Sizin tarafınızdan bitirildi.";
    public const string AlreadyPausedCode = "FULL_STOCK_RECONCILE_ALREADY_PAUSED";
    public const string AlreadyPausedMessage = "Uzlaştırma zaten duraklatılmış; Devam Et ile sürdürün ya da Çalışmayı Bitir ile sonlandırın.";

    public static string CancelledMessage(string store, string reason, int sent, int left) =>
        $"{store}: tam stok uzlaştırma iptal edildi. Neden: {reason.TrimEnd('.')}. {Tr(sent)} teklif gönderildi, {Tr(left)} teklif kaldı. Yeniden göndermek için yeni bir tam stok uzlaştırması başlatın.";

    public const string DoneTitle = "Tam Stok Uzlaştırma Tamamlandı";
    public const string PausedTitle = "Tam Stok Uzlaştırma Duraklatıldı";

    public static string DoneMessage(string store, int sent, int applied, int rejected, int unknown) =>
        $"{store}: tam stok uzlaştırma bitti; {Tr(sent)} teklifin stoğu gönderildi; {Tr(applied)} uygulandı, {Tr(rejected)} reddedildi, {Tr(unknown)} belirsiz.";

    public static string PausedMessage(string store, int lines, int refused) =>
        $"{store}: tam stok uzlaştırma duraklatıldı; son partideki {lines} satırın {refused} tanesi reddedildi ya da sonucu belirsiz kaldı. Nedenleri İşlem Takibi’nde; uygunsa Devam Et ile sürdürün.";
}

public sealed record FullStockReconcileRequest(IReadOnlyList<Guid>? ConnectionIds);

public sealed record FullStockReconcileScheduleCommand(string Frequency, int Hour, int DayOfWeek);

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
    Guid? ActiveRunId);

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
    DateTimeOffset? CompletedAt);

public sealed record FullStockReconcileScheduleView(string Frequency, int Hour, int DayOfWeek, DateTimeOffset? LastStartedAt, long Version);

public sealed record FullStockReconcileConnectionView(
    Guid ConnectionId,
    string PlatformCode,
    string DisplayName,
    bool AutomaticWritesOpen,
    FullStockReconcileScheduleView Schedule,
    FullStockReconcileRunView? Run);

public sealed record FullStockReconcileStarted(IReadOnlyList<FullStockReconcileRunView> Runs, IReadOnlyList<FullStockReconcileExclusion> Skipped, bool Replayed);

public interface IFullStockReconcileService
{
    Task<ServiceResult<IReadOnlyList<FullStockReconcileConnectionView>>> OverviewAsync(Guid tenantId, Guid? connectionId, CancellationToken cancellationToken);
    Task<ServiceResult<FullStockReconcilePreview>> PreviewAsync(Guid tenantId, FullStockReconcileRequest request, CancellationToken cancellationToken);
    Task<ServiceResult<JobExportFile>> ExportPreviewAsync(Guid tenantId, FullStockReconcileRequest request, CancellationToken cancellationToken);
    Task<ServiceResult<FullStockReconcileStarted>> StartAsync(Guid tenantId, Guid? actorUserId, FullStockReconcileRequest request, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<FullStockReconcileRunView>> StopAsync(Guid tenantId, Guid? actorUserId, Guid runId, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<FullStockReconcileRunView>> EndAsync(Guid tenantId, Guid? actorUserId, Guid runId, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<FullStockReconcileRunView>> ResumeAsync(Guid tenantId, Guid? actorUserId, Guid runId, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<FullStockReconcileScheduleView>> SetScheduleAsync(Guid tenantId, Guid? actorUserId, Guid connectionId, FullStockReconcileScheduleCommand command, CancellationToken cancellationToken);
}
