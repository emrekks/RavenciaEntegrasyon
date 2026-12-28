using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// The owner's side of "Stok ve Fiyat Kontrolü" (FullStockReconcilePolicy): what a run would send (read only, with the Excel
// list), Başlat, Durdur, Devam Et and the connection's schedule. A start plans every chosen connection again under the
// tenant's lock, stores the plan on the run and queues its first round now; the rounds (PriceStockService.FullStockRoundAsync)
// send it batch by batch. Nothing here sends to a marketplace.
public sealed class FullStockReconcileService(AppDbContext db, TimeProvider timeProvider, IConfiguration configuration) : IFullStockReconcileService
{
    private const string AuditAction = "FULL_STOCK_RECONCILE";

    private sealed record Target(PlatformConnection Connection, string? SkipReason);

    private async Task<List<Target>> TargetsAsync(Guid tenantId, IReadOnlyCollection<Guid>? connectionIds, CancellationToken cancellationToken)
    {
        var ids = (connectionIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
        var connections = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && FullStockReconcileRuns.Platforms.Contains(x.PlatformCode) && x.Status != "DELETED" && (ids.Length == 0 || ids.Contains(x.Id)))
            .OrderBy(x => x.PlatformCode).ThenBy(x => x.DisplayName)
            .ToListAsync(cancellationToken);
        var open = await AutomaticPriceStockWrites.OpenConnectionIdsAsync(db, tenantId, connections.Select(x => x.Id).ToArray(), cancellationToken);
        var global = FullStockReconcileRuns.GlobalWritesEnabled(configuration);
        return connections.Select(connection => new Target(connection, FullStockReconcileRuns.SkipReason(connection, open.Contains(connection.Id), global))).ToList();
    }

    public async Task<ServiceResult<IReadOnlyList<FullStockReconcileConnectionView>>> OverviewAsync(Guid tenantId, Guid? connectionId, CancellationToken cancellationToken)
    {
        var targets = await TargetsAsync(tenantId, connectionId is { } one ? [one] : null, cancellationToken);
        if (connectionId is not null && targets.Count == 0) return ServiceResult<IReadOnlyList<FullStockReconcileConnectionView>>.Fail("RESOURCE_NOT_FOUND", "Bağlantı bulunamadı.", 404);
        var ids = targets.Select(x => x.Connection.Id).ToArray();
        var schedules = await db.FullStockReconcileSchedules.AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.ConnectionId)).ToDictionaryAsync(x => x.ConnectionId, cancellationToken);
        // Only each connection's newest run is read whole: a run keeps its plan (PlannedJson), and reading every run sent 7 MB (live 22 Dec 2026).
        // Two runs with one CreatedAt: the later id (version 7, so in creation order), never whichever row the database's plan meets first.
        var newestIds = await db.FullStockReconcileRuns.AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.ConnectionId))
            .GroupBy(x => x.ConnectionId).Select(group => group.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Select(x => x.Id).First()).ToListAsync(cancellationToken);
        var runs = (await RunsAsync(tenantId, newestIds, cancellationToken)).Values.ToDictionary(x => x.ConnectionId);
        var completed = await db.FullStockReconcileRuns.AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.ConnectionId) && x.Status == FullStockReconcilePolicy.Completed && x.Breaker == null)
            .GroupBy(x => x.ConnectionId).Select(group => new { ConnectionId = group.Key, At = group.Max(x => x.CompletedAt) }).ToDictionaryAsync(x => x.ConnectionId, x => x.At, cancellationToken);
        var now = timeProvider.GetUtcNow();
        var problems = await OpenDiffProblemsAsync(tenantId, cancellationToken);
        // A recovery run that completed while its first run still has missing offers (one of the version before 2 Dec 2026
        // counted refused lines as sent) shows them, so Eksikleri Gönder stays reachable from the run the panel shows.
        var chainMissing = new Dictionary<Guid, int>();
        foreach (var run in runs.Values.Where(x => x.Status == FullStockReconcilePolicy.Completed && x.RequestKey.StartsWith(FullStockReconcilePolicy.MissingRequestPrefix, StringComparison.Ordinal)))
            chainMissing[run.Id] = (await FullStockReconcileRuns.UnsentAsync(db, run, cancellationToken, targets.First(x => x.Connection.Id == run.ConnectionId).Connection.PlatformCode)).Count;
        // SHADOW and DIFF (plan of 2 Dec 2026, §6.1): the read or proof under way (its pages), the last such run that reached its
        // end, and A3's gate over the last SHADOW nights.
        var nightlyRuns = await FinishedNightsAsync(tenantId, ids, 60, cancellationToken);
        var lastNightlyIds = nightlyRuns.ToDictionary(x => x.Key, x => x.Value.FirstOrDefault(night => night.Id != runs.GetValueOrDefault(x.Key)?.Id)?.Id);
        var lastNightlies = await RunsAsync(tenantId, lastNightlyIds.Values.OfType<Guid>().ToArray(), cancellationToken);
        var readingIds = runs.Values.Where(x => x.Status == FullStockReconcilePolicy.Running && x.Phase is FullStockReconcilePhases.Read or FullStockReconcilePhases.Verify)
            .Select(x => x.Phase == FullStockReconcilePhases.Read ? x.ReadComparisonRunId : x.VerifyComparisonRunId).Where(x => x is not null).Select(x => x!.Value).ToArray();
        var reading = await db.MarketplaceComparisonRuns.AsNoTracking().Where(x => x.TenantId == tenantId && readingIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => new { x.PagesRead, x.ListingsRead }, cancellationToken);
        FullStockReconcileRunView WithProgress(FullStockReconcileRunView view, FullStockReconcileRun run)
        {
            var comparisonId = run.Phase == FullStockReconcilePhases.Read ? run.ReadComparisonRunId : run.Phase == FullStockReconcilePhases.Verify ? run.VerifyComparisonRunId : null;
            return view.Nightly is not null && comparisonId is { } id && reading.TryGetValue(id, out var progress)
                ? view with { Nightly = view.Nightly with { ReadPages = progress.PagesRead, ReadListings = progress.ListingsRead } }
                : view;
        }
        return ServiceResult<IReadOnlyList<FullStockReconcileConnectionView>>.Ok(targets.Select(target =>
        {
            var (hour, minute) = FullStockReconcilePolicy.DefaultTime(target.Connection.PlatformCode);
            var schedule = schedules.TryGetValue(target.Connection.Id, out var row) ? ScheduleView(row) : new FullStockReconcileScheduleView(FullStockReconcilePolicy.Off, hour, 1, null, 0, minute);
            var minutesPerBatch = FullStockReconcileRuns.MinutesPerBatch(configuration, target.Connection.PlatformCode);
            var nightly = nightlyRuns.GetValueOrDefault(target.Connection.Id) ?? [];
            runs.TryGetValue(target.Connection.Id, out var run);
            var lastNightly = lastNightlyIds.GetValueOrDefault(target.Connection.Id) is { } lastId ? lastNightlies.GetValueOrDefault(lastId) : null;
            return new FullStockReconcileConnectionView(target.Connection.Id, target.Connection.PlatformCode, target.Connection.DisplayName, target.SkipReason is null, schedule,
                run is not null ? WithProgress(FullStockReconcileRuns.View(run, now, minutesPerBatch) with { Missing = chainMissing.GetValueOrDefault(run.Id, run.MissingCount) }, run) : null,
                completed.GetValueOrDefault(target.Connection.Id),
                lastNightly is null ? null : FullStockReconcileRuns.View(lastNightly, now, minutesPerBatch),
                Gate(target.Connection.PlatformCode, nightly), problems.GetValueOrDefault(target.Connection.Id));
        }).ToList());
    }

    // The open "Gece Kontrolünde Kapanmayan Fark" records by connection: their count (the one Sorunlar shows).
    private async Task<Dictionary<Guid, int>> OpenDiffProblemsAsync(Guid tenantId, CancellationToken cancellationToken) =>
        (await db.OperationalIssues.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Kind == OperationalIssueKinds.ReconcileOpenDiff && x.Status != IssueStatus.Resolved && x.ConnectionId != null)
            .Select(x => new { ConnectionId = x.ConnectionId!.Value, x.OccurrenceCount }).ToListAsync(cancellationToken))
        .GroupBy(x => x.ConnectionId).ToDictionary(group => group.Key, group => group.Max(x => x.OccurrenceCount));

    // What the gate reads of a finished night, without the run's plan (PlannedJson: 3 MB over 104 nights, live 22 Dec 2026).
    private sealed record FinishedNight(Guid Id, Guid ConnectionId, string Mode, DateTimeOffset? CompletedAt, int? ListingsRead, int? UnreadableSentCount, int? UnreadableNotSendableCount,
        string? OutcomeJson, string? FallbackReason);

    // The scheduled SHADOW and DIFF nights that reached their end, by connection, newest first (at most take in all).
    private async Task<Dictionary<Guid, List<FinishedNight>>> FinishedNightsAsync(Guid tenantId, Guid[] connectionIds, int take, CancellationToken cancellationToken) =>
        (await db.FullStockReconcileRuns.AsNoTracking()
            .Where(x => x.TenantId == tenantId && connectionIds.Contains(x.ConnectionId) && x.Mode != FullStockReconcileModes.Full
                && x.Phase == FullStockReconcilePhases.Done && x.Trigger == FullStockReconcilePolicy.ScheduledTrigger && x.Cycle == null)
            .OrderByDescending(x => x.CompletedAt).ThenByDescending(x => x.Id).Take(take)
            .Select(x => new FinishedNight(x.Id, x.ConnectionId, x.Mode, x.CompletedAt, x.ListingsRead, x.UnreadableSentCount, x.UnreadableNotSendableCount, x.OutcomeJson, x.FallbackReason))
            .ToListAsync(cancellationToken))
        .GroupBy(x => x.ConnectionId).ToDictionary(group => group.Key, group => group.ToList());

    private async Task<Dictionary<Guid, FullStockReconcileRun>> RunsAsync(Guid tenantId, IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken) =>
        runIds.Count == 0 ? [] : await db.FullStockReconcileRuns.AsNoTracking().Where(x => x.TenantId == tenantId && runIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);

    // A3's gate in one place (the window and the morning summary read it): the connection's SHADOW nights that reached their
    // end, newest first. PTT AVM never goes DIFF (FullStockReconcileModes.Allowed): its gate says so and is never ready.
    private static FullStockReconcileShadowGate Gate(string platformCode, IReadOnlyList<FinishedNight> nightly)
    {
        var nights = nightly.Where(x => x.Mode == FullStockReconcileModes.Shadow).OrderByDescending(x => x.CompletedAt).ThenByDescending(x => x.Id)
            .Select(x =>
                new NightlyShadowNight(x.ListingsRead ?? 0, (x.UnreadableSentCount ?? 0) + (x.UnreadableNotSendableCount ?? 0),
                    FullStockReconcileNightly.Tally(x.OutcomeJson).GetValueOrDefault(NightlyReconcileOutcomes.MissedByDiffKey),
                    x.FallbackReason is not null, FullStockReconcileNightly.Proven(FullStockReconcileNightly.Tally(x.OutcomeJson))))
            .ToList();
        var gate = NightlyGatePolicy.Evaluate(nights, platformCode);
        return FullStockReconcileModes.Allowed(platformCode, FullStockReconcileModes.Diff)
            ? new(gate.Nights, gate.MissedByDiff, gate.UnreadableShare, gate.Fallbacks, gate.Ready, gate.Reasons)
            : new(gate.Nights, gate.MissedByDiff, gate.UnreadableShare, gate.Fallbacks, false, [FullStockReconcileModes.PttAvmDiffRefused]);
    }

    // The morning summary (phase A4): per marketplace connection its nightly way, whether DIFF may be chosen, its last SHADOW or
    // DIFF run that reached its end with its line, and the gate. Reads only.
    public async Task<IReadOnlyList<FullStockReconcileNightlySummary>> NightlyAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var targets = await TargetsAsync(tenantId, null, cancellationToken);
        var ids = targets.Select(x => x.Connection.Id).ToArray();
        var modes = await db.FullStockReconcileSchedules.AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.ConnectionId)).ToDictionaryAsync(x => x.ConnectionId, x => x.Mode, cancellationToken);
        var nightly = await FinishedNightsAsync(tenantId, ids, 30 * Math.Max(1, ids.Length), cancellationToken);
        var lastRuns = await RunsAsync(tenantId, nightly.Values.Select(nights => nights[0].Id).ToArray(), cancellationToken);
        var now = timeProvider.GetUtcNow();
        var problems = await OpenDiffProblemsAsync(tenantId, cancellationToken);
        return targets.Select(target =>
        {
            var platform = target.Connection.PlatformCode;
            var runs = nightly.GetValueOrDefault(target.Connection.Id) ?? [];
            var last = runs.Count == 0 ? null : lastRuns.GetValueOrDefault(runs[0].Id);
            var view = last is null ? null : FullStockReconcileRuns.View(last, now, FullStockReconcileRuns.MinutesPerBatch(configuration, platform));
            var allowed = FullStockReconcileModes.Allowed(platform, FullStockReconcileModes.Diff);
            var mode = FullStockReconcileModes.Effective(platform, FullStockReconcileModes.Parse(modes.GetValueOrDefault(target.Connection.Id)) ?? FullStockReconcileModes.Full);
            return new FullStockReconcileNightlySummary(target.Connection.Id, platform, target.Connection.DisplayName, mode, allowed, allowed ? null : FullStockReconcileModes.PttAvmDiffRefused,
                view, view?.Nightly is { } figures ? NightlySummaryText.Line(view.Mode, view.Sent, figures) : null, Gate(platform, runs), problems.GetValueOrDefault(target.Connection.Id));
        }).ToList();
    }

    public async Task<ServiceResult<IReadOnlyList<FullStockReconcileLineView>>> LinesAsync(Guid tenantId, Guid runId, bool openOnly, CancellationToken cancellationToken)
    {
        if (!await db.FullStockReconcileRuns.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == runId, cancellationToken))
            return ServiceResult<IReadOnlyList<FullStockReconcileLineView>>.Fail("RESOURCE_NOT_FOUND", "Tam stok uzlaştırması bulunamadı.", 404);
        var open = NightlyReconcileOutcomes.ProblemCodes.Concat(NightlyReconcileOutcomes.NotProvenCodes).ToArray();
        var rows = await (from line in db.FullStockReconcileLines.AsNoTracking()
                          join variant in db.ProductVariants.AsNoTracking() on new { line.TenantId, Id = line.VariantId } equals new { variant.TenantId, variant.Id } into variants
                          from variant in variants.DefaultIfEmpty()
                          where line.TenantId == tenantId && line.RunId == runId && (!openOnly || line.ReadOutcome == NightlyReadKinds.MissingConfirmed || line.Outcome != null && open.Contains(line.Outcome))
                          orderby variant.ModelCode, variant.Sku
                          select new { line, Sku = variant == null ? null : variant.Sku, ModelCode = variant == null ? null : variant.ModelCode })
            .Take(5000).ToListAsync(cancellationToken);
        return ServiceResult<IReadOnlyList<FullStockReconcileLineView>>.Ok(rows.Select(row => new FullStockReconcileLineView(row.line.VariantId, row.Sku, row.ModelCode, row.line.ReadOutcome,
            (row.line.DiffFields ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries), row.line.Outcome, row.line.Outcome is null ? null : NightlyReconcileOutcomes.Label(row.line.Outcome),
            row.line.Outcome is null ? null : NightlyReconcileOutcomes.Kind(row.line.Outcome), row.line.OutcomeNote, row.line.PanelStockAtRead, row.line.MarketStockAtRead, row.line.SentQuantity, row.line.VerifyStock,
            row.line.PanelSaleAtRead, row.line.MarketSaleAtRead, row.line.SentSalePrice, row.line.VerifySale, NightlyReconcileOutcomes.CountsAsProblem(row.line.Outcome, row.line.ReadOutcome, row.line.MarketStockAtRead))).ToList());
    }

    private static FullStockReconcileScheduleView ScheduleView(FullStockReconcileSchedule row) =>
        new(row.Frequency, row.Hour, row.DayOfWeek, row.LastStartedAt, row.Version, row.Minute, row.LastSkippedAt, row.LastSkipReason, FullStockReconcileModes.Parse(row.Mode) ?? FullStockReconcileModes.Full, row.CycleMode,
            row.ClosedFrequency, row.ClosedCycleMode);

    private FullStockReconcileConnectionSummary Summary(PlatformConnection connection, FullStockReconcileRuns.Plan plan, int batch, Guid? activeRunId) =>
        new(connection.Id, connection.PlatformCode, connection.DisplayName, true, null, plan.Lines.Count, plan.Zero, plan.Lines.Count - plan.Zero, plan.NeverSent, plan.Units.Count,
            batch,
                FullStockReconcilePolicy.ExpectedMinutes(plan.Units.Count, batch,
                    FullStockReconcileRuns.MinutesPerBatch(configuration, connection.PlatformCode)),
                FullStockReconcilePolicy.PriceNoteFor(connection.PlatformCode), plan.Excluded, activeRunId,
            plan.PriceChanges, plan.PriceUp, plan.PriceDown, plan.PriceUnknown, plan.PriceChangeTotal, plan.PriceChangeLargest, plan.PriceChangeLargestShare);

    // Devam Et's summary: what the paused run's remaining units send now, prices included, as Başlat's summary shows it.
    public async Task<ServiceResult<FullStockReconcilePreview>> ResumePreviewAsync(Guid tenantId, Guid runId, CancellationToken cancellationToken)
    {
        var run = await db.FullStockReconcileRuns.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == runId, cancellationToken);
        if (run is null) return ServiceResult<FullStockReconcilePreview>.Fail("RESOURCE_NOT_FOUND", "Stok ve fiyat kontrolü bulunamadı.", 404);
        if (run.Status != FullStockReconcilePolicy.Paused) return ServiceResult<FullStockReconcilePreview>.Fail("FULL_STOCK_RECONCILE_NOT_PAUSED", "Yalnız duraklatılmış bir kontrolün kalanı gösterilir.", 409);
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == run.ConnectionId, cancellationToken);
        if (connection is null) return ServiceResult<FullStockReconcilePreview>.Fail("RESOURCE_NOT_FOUND", "Bağlantı bulunamadı.", 404);
        var remaining = FullStockReconcileRuns.Units(run).Skip(run.Cursor).SelectMany(unit => unit).Distinct().ToArray();
        var plan = await FullStockReconcileRuns.PlanAsync(db, tenantId, connection, cancellationToken, remaining);
        var summary = Summary(connection, plan, run.BatchSize, null);
        return ServiceResult<FullStockReconcilePreview>
            .Ok(new(FullStockReconcilePolicy.Warning, summary.ToSend, summary.Zero,
                FullStockReconcilePolicy.ConfirmText(summary.ToSend, summary.Zero, summary.PriceUp, summary.PriceDown, summary.PriceUnknown),
                [summary]));
    }

    public async Task<ServiceResult<FullStockReconcilePreview>> PreviewAsync(Guid tenantId, FullStockReconcileRequest request, CancellationToken cancellationToken)
    {
        var targets = await TargetsAsync(tenantId, request.ConnectionIds, cancellationToken);
        if (targets.Count == 0) return ServiceResult<FullStockReconcilePreview>.Fail("RESOURCE_NOT_FOUND", "Bağlantı bulunamadı.", 404);
        var ids = targets.Select(x => x.Connection.Id).ToArray();
        var active = await db.FullStockReconcileRuns.AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.ConnectionId) && x.Status == FullStockReconcilePolicy.Running)
            .ToDictionaryAsync(x => x.ConnectionId, x => x.Id, cancellationToken);
        var summaries = new List<FullStockReconcileConnectionSummary>();
        foreach (var target in targets)
        {
            var connection = target.Connection;
            var batch = FullStockReconcileRuns.BatchSize(configuration, connection.PlatformCode);
            var priceNote = FullStockReconcilePolicy.PriceNoteFor(connection.PlatformCode);
            if (target.SkipReason is not null)
            {
                summaries.Add(new(connection.Id, connection.PlatformCode, connection.DisplayName, false, target.SkipReason, 0, 0, 0, 0, 0, batch, 0, priceNote, [], active.TryGetValue(connection.Id, out var skippedRun) ? skippedRun : null));
                continue;
            }
            var plan = await FullStockReconcileRuns.PlanAsync(db, tenantId, connection, cancellationToken);
            summaries.Add(Summary(connection, plan, batch, active.TryGetValue(connection.Id, out var runId) ? runId : null));
        }
        var toSend = summaries.Where(x => x.Eligible && x.ActiveRunId is null).Sum(x => x.ToSend);
        var zero = summaries.Where(x => x.Eligible && x.ActiveRunId is null).Sum(x => x.Zero);
        var counted = summaries.Where(x => x.Eligible && x.ActiveRunId is null).ToList();
        return ServiceResult<FullStockReconcilePreview>
            .Ok(new(FullStockReconcilePolicy.Warning, toSend, zero,
                FullStockReconcilePolicy.ConfirmText(toSend, zero, counted.Sum(x => x.PriceUp), counted.Sum(x => x.PriceDown),
                    counted.Sum(x => x.PriceUnknown)),
                summaries));
    }

    public async Task<ServiceResult<JobExportFile>> ExportPreviewAsync(Guid tenantId, FullStockReconcileRequest request, CancellationToken cancellationToken)
    {
        var targets = (await TargetsAsync(tenantId, request.ConnectionIds, cancellationToken)).Where(x => x.SkipReason is null).ToList();
        var rows = new List<IReadOnlyList<object?>>();
        foreach (var target in targets)
        {
            var plan = await FullStockReconcileRuns.PlanAsync(db, tenantId, target.Connection, cancellationToken);
            foreach (var line in plan.Lines)
                rows.Add([target.Connection.DisplayName, line.Sku, line.ModelCode, (double)line.Available, (double)line.SafetyStock, (double)line.Quantity,
                    line.PreviousSalePrice is null ? null : (double)line.PreviousSalePrice, line.SalePrice is null ? null : (double)line.SalePrice, line.PriceChange is null ? null : (double)line.PriceChange.Value,
                    line.SalePrice is not null && line.PreviousSalePrice is null ? "Evet" : null,
                    line.LastSentQuantity is null ? null : (double)line.LastSentQuantity, line.LastSentAt?.ToOffset(TurkeyClock.Offset).ToString("dd.MM.yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture) ?? "hiç gönderilmedi"]);
        }
        var file = await JobExportWorkbook.WriteAsync("Stok ve Fiyat Kontrolü",
            ["Mağaza", "Varyant Kodu", "Model Kodu", "Panelde Kullanılabilir", "Güvenlik Stoğu", "Gönderilecek Stok", "Pazaryerindeki Son Fiyat", "Gönderilecek Fiyat", "Fiyat Farkı", "Fiyat İlk Kez Gidecek", "Son Gönderilen Stok", "Son Gönderim"],
            [22, 26, 18, 14, 12, 14, 16, 16, 12, 14, 14, 18], Rows(rows), cancellationToken);
        return ServiceResult<JobExportFile>.Ok(new($"tam-stok-fiyat-uzlastirma-{timeProvider.GetUtcNow().ToOffset(TurkeyClock.Offset):yyyyMMdd-HHmm}.xlsx", file));
    }

    private static async IAsyncEnumerable<IReadOnlyList<object?>> Rows(IReadOnlyList<IReadOnlyList<object?>> rows)
    {
        foreach (var row in rows) yield return row;
        await Task.CompletedTask;
    }

    public async Task<ServiceResult<FullStockReconcileStarted>> StartAsync(Guid tenantId, Guid? actorUserId, FullStockReconcileRequest request, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        if (request.ConnectionIds is not { Count: > 0 }) return ServiceResult<FullStockReconcileStarted>.Fail("VALIDATION_FAILED", "En az bir bağlantı seçin.", 422);
        // The owner may run the nightly SHADOW or DIFF way by hand to see it at once; FULL (the default) is as before.
        var mode = request.Mode is null ? FullStockReconcileModes.Full : FullStockReconcileModes.Parse(request.Mode);
        if (mode is null) return ServiceResult<FullStockReconcileStarted>.Fail("VALIDATION_FAILED", "Yöntem Tam Gönderim, Gölge ya da Yalnız Farkı Gönder olmalıdır.", 422);
        var keyHash = FullStockReconcileRuns.RequestKeyHash(idempotencyKey);
        var requestKey = RequestKeyMatches.ReconcileStart(keyHash, request.ConnectionIds, mode);
        var now = timeProvider.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // One start at a time per tenant: the open-run check and the insert cannot interleave.
        await FullStockReconcileRuns.LockTenantAsync(db, tenantId, cancellationToken);
        var replay = await db.FullStockReconcileRuns.AsNoTracking().Where(x => x.TenantId == tenantId && (x.RequestKey == keyHash || x.RequestKey.StartsWith(keyHash + ":"))).ToListAsync(cancellationToken);
        // Its runs answer the press again, a store it had to skip included; other stores or another way under the key are another
        // start, refused. A run from before the list was kept has none: only a start of exactly its stores is taken for the same.
        if (replay.Any(run => run.RequestKey == keyHash ? run.Mode != mode : run.RequestKey != requestKey)
            || replay.Any(run => run.RequestKey == keyHash) && !replay.Select(run => run.ConnectionId).ToHashSet().SetEquals(request.ConnectionIds)) return SalesResults.KeyConflict<FullStockReconcileStarted>("stok ve fiyat kontrolü");
        if (replay.Count > 0) return ServiceResult<FullStockReconcileStarted>.Ok(new(replay.Select(run => FullStockReconcileRuns.View(run, now, FullStockReconcilePolicy.AssumedBatchMinutes)).ToList(), [], true));
        var targets = await TargetsAsync(tenantId, request.ConnectionIds, cancellationToken);
        // PTT AVM runs FULL or SHADOW only (FullStockReconcileModes.Allowed): a DIFF start for it is refused, nothing starts.
        if (targets.FirstOrDefault(target => !FullStockReconcileModes.Allowed(target.Connection.PlatformCode, mode)) is { } refused)
            return ServiceResult<FullStockReconcileStarted>
                .Fail("VALIDATION_FAILED",
                    $"{refused.Connection.DisplayName}: PttAVM renk ve beden başına stok ve fiyatı okutmadığı için Yalnız Farkı Gönder kullanılamaz; Tam Gönderim ya da Gölge seçin.",
                    422);
        // Started by hand it reads the whole store: outside the installation's own workspace an hour lies between two starts (ManualReadWait).
        DateTimeOffset? byHandSince = actorUserId is null || await HostWorkspace.IsHostAsync(db, tenantId, cancellationToken) ? null : now - ManualReadWait.Slow;
        var started = new List<FullStockReconcileRun>();
        var skipped = new List<FullStockReconcileExclusion>();
        foreach (var target in targets)
        {
            var connection = target.Connection;
            if (target.SkipReason is not null) { skipped.Add(new($"{connection.DisplayName}: {target.SkipReason}", 0)); continue; }
            var open = await db.FullStockReconcileRuns.Where(x => x.TenantId == tenantId && x.ConnectionId == connection.Id
                && (x.Status == FullStockReconcilePolicy.Running || x.Status == FullStockReconcilePolicy.Paused))
                .ToListAsync(cancellationToken);
            if (open.Any(x => x.Status == FullStockReconcilePolicy.Running)) { skipped.Add(new($"{connection.DisplayName}: {FullStockReconcilePolicy.AlreadyRunningMessage}", 0)); continue; }
            if (byHandSince is { } since && await db.FullStockReconcileRuns.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connection.Id && x.Trigger == FullStockReconcilePolicy.ManualTrigger
                    && x.RequestedByUserId != null && !x.RequestKey.StartsWith(FullStockReconcilePolicy.MissingRequestPrefix))
                    // Devam Et reads the store again (ResumeCoreAsync): the later of the two counts.
                    .Select(x => x.PausedSeconds > 0 ? x.PhaseChangedAt ?? x.CreatedAt : x.CreatedAt).Where(at => at > since).MaxAsync(at => (DateTimeOffset?)at, cancellationToken) is { } last)
            {
                skipped.Add(new(ManualReadWait.ControlMessage(connection.DisplayName, last - since), 0));
                continue;
            }
            // A paused run gives way to the new one.
            foreach (var paused in open) { paused.Status = FullStockReconcilePolicy.Cancelled; paused.CompletedAt = now; paused.UpdatedAt = now; paused.BumpVersion(); }
            if (mode != FullStockReconcileModes.Full)
            {
                // SHADOW and DIFF open in READ with no plan; the plan is made from the read (FullStockReconcileNightly).
                if (!await FullStockReconcileRuns.AnyCandidateAsync(db, tenantId, connection.Id, cancellationToken)) { skipped.Add(new($"{connection.DisplayName}: gönderilecek bağlı teklif yok.", 0)); continue; }
                var nightly = FullStockReconcileRuns.NewNightlyRun(tenantId, connection.Id, mode, FullStockReconcilePolicy.ManualTrigger, actorUserId, requestKey, FullStockReconcileRuns.BatchSize(configuration, connection.PlatformCode), now);
                db.FullStockReconcileRuns.Add(nightly);
                await FullStockReconcileRuns.QueueRoundAsync(db, nightly, correlationId, now, now, null, cancellationToken);
                started.Add(nightly);
                continue;
            }
            var plan = await FullStockReconcileRuns.PlanAsync(db, tenantId, connection, cancellationToken);
            await FullStockReconcileRuns.RecordDraftHeldAsync(db, tenantId, connection.Id, plan, now, cancellationToken);
            if (plan.Units.Count == 0) { skipped.Add(new($"{connection.DisplayName}: gönderilecek bağlı teklif yok.", 0)); continue; }
            var run = FullStockReconcileRuns.NewRun(tenantId, connection.Id, plan, FullStockReconcilePolicy.ManualTrigger, actorUserId, requestKey, FullStockReconcileRuns.BatchSize(configuration, connection.PlatformCode), now);
            db.FullStockReconcileRuns.Add(run);
            await FullStockReconcileRuns.QueueRoundAsync(db, run, correlationId, now, now, null, cancellationToken);
            started.Add(run);
        }
        if (started.Count == 0)
        {
            // The issues of held PTT AVM products and the paused runs given way are kept even when nothing starts.
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            var code = skipped.Any(x => x.Reason.EndsWith(FullStockReconcilePolicy.AlreadyRunningMessage, StringComparison.Ordinal)) ? FullStockReconcilePolicy.AlreadyRunningCode : FullStockReconcilePolicy.NothingToSendCode;
            return ServiceResult<FullStockReconcileStarted>.Fail(code, string.Join(" ", skipped.Select(x => x.Reason.TrimEnd('.') + ".")), code == FullStockReconcilePolicy.AlreadyRunningCode ? 409 : 422);
        }
        foreach (var run in started)
            Audit(tenantId, actorUserId, run.ConnectionId, run.Mode == FullStockReconcileModes.Full
                ? $"Başlatıldı: {run.PlannedCount} teklif, {run.ZeroCount} tanesi 0."
                : $"Başlatıldı: {FullStockReconcileModes.Label(run.Mode)}; önce pazaryeri okunur.", correlationId, now);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var platformOf = targets.ToDictionary(x => x.Connection.Id, x => x.Connection.PlatformCode);
        return ServiceResult<FullStockReconcileStarted>.Ok(new(started.Select(run => FullStockReconcileRuns.View(run, now, FullStockReconcileRuns.MinutesPerBatch(configuration, platformOf[run.ConnectionId]))).ToList(), skipped, false));
    }

    // A run's round saving at the same moment (the run's Version) makes Durdur or Çalışmayı Bitir say so instead of failing:
    // nothing of the press was saved, the owner presses again on the run as it is now.
    public Task<ServiceResult<FullStockReconcileRunView>> StopAsync(Guid tenantId, Guid? actorUserId, Guid runId, string correlationId, CancellationToken cancellationToken) =>
        AnswerChangedAsync(() => StopCoreAsync(tenantId, actorUserId, runId, correlationId, cancellationToken));

    public Task<ServiceResult<FullStockReconcileRunView>> EndAsync(Guid tenantId, Guid? actorUserId, Guid runId, string correlationId, CancellationToken cancellationToken) =>
        AnswerChangedAsync(() => EndCoreAsync(tenantId, actorUserId, runId, correlationId, cancellationToken));

    private async Task<ServiceResult<FullStockReconcileRunView>> AnswerChangedAsync(Func<Task<ServiceResult<FullStockReconcileRunView>>> action)
    {
        try { return await action(); }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return ServiceResult<FullStockReconcileRunView>.Fail("FULL_STOCK_RECONCILE_CHANGED", "Uzlaştırma bu sırada ilerledi; durumunu yenileyip yeniden deneyin.", 409);
        }
    }


    // Durdur: the owner's own stop pauses the run (Devam Et continues it); its waiting jobs go, a batch being sent finishes.
    private async Task<ServiceResult<FullStockReconcileRunView>> StopCoreAsync(Guid tenantId, Guid? actorUserId, Guid runId, string correlationId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var run = await db.FullStockReconcileRuns.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == runId, cancellationToken);
        if (run is null) return ServiceResult<FullStockReconcileRunView>.Fail("RESOURCE_NOT_FOUND", "Stok ve fiyat kontrolü bulunamadı.", 404);
        // Scan of 1 Dec 2026 (O-6): a stop of a run that is not running says so instead of answering "done".
        if (run.Status == FullStockReconcilePolicy.Paused) return ServiceResult<FullStockReconcileRunView>.Fail(FullStockReconcilePolicy.AlreadyPausedCode, FullStockReconcilePolicy.AlreadyPausedMessage, 409);
        if (run.Status != FullStockReconcilePolicy.Running) return ServiceResult<FullStockReconcileRunView>.Fail("FULL_STOCK_RECONCILE_NOT_RUNNING", "Bu stok ve fiyat kontrolü bitmiş ya da iptal edilmiş.", 409);
        run.Status = FullStockReconcilePolicy.Paused; run.PauseReason = FullStockReconcilePolicy.StoppedReason; run.PausedAt = now; run.UpdatedAt = now; run.BumpVersion();
        await FullStockReconcileRuns.StopWaitingWorkAsync(db, run, now, cancellationToken);
        // Plan §1.2: a stop while reading stops the read too (Devam Et reads again: the old read is stale). A stop while waiting
        // for or reading the proof only pauses; Devam Et goes back to the proof.
        if (run.Mode != FullStockReconcileModes.Full && run.Phase == FullStockReconcilePhases.Read) await FullStockReconcileNightly.CancelComparisonsAsync(db, run, now, cancellationToken, configuration);
        Audit(tenantId, actorUserId, run.ConnectionId, $"Durduruldu: {run.ProcessedCount}/{run.PlannedCount}.", correlationId, now);
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<FullStockReconcileRunView>.Ok(await ViewAsync(run, now, cancellationToken));
    }

    // Çalışmayı Bitir (O-6): the owner ends a running or paused run; it is cancelled with what was sent and what is left, and
    // its one notice. A batch already submitted finishes on its own; one not yet sent is withdrawn.
    private async Task<ServiceResult<FullStockReconcileRunView>> EndCoreAsync(Guid tenantId, Guid? actorUserId, Guid runId, string correlationId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var run = await db.FullStockReconcileRuns.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == runId, cancellationToken);
        if (run is null) return ServiceResult<FullStockReconcileRunView>.Fail("RESOURCE_NOT_FOUND", "Stok ve fiyat kontrolü bulunamadı.", 404);
        if (run.Status is not (FullStockReconcilePolicy.Running or FullStockReconcilePolicy.Paused)) return ServiceResult<FullStockReconcileRunView>
            .Fail("FULL_STOCK_RECONCILE_NOT_RUNNING", "Bu stok ve fiyat kontrolü zaten bitmiş ya da iptal edilmiş.", 409);
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == run.ConnectionId, cancellationToken);
        Audit(tenantId, actorUserId, run.ConnectionId, $"Bitirildi: {run.ProcessedCount}/{run.PlannedCount}.", correlationId, now);
        // Plan §1.2: a SHADOW or DIFF run ended in its proof has sent everything: its unproven lines close as "not proven
        // (ended)" and the run completes as a sent run does (Eksik Bitti and Eksikleri Gönder unchanged).
        if (run.Mode != FullStockReconcileModes.Full && run.Phase is FullStockReconcilePhases.VerifyWait or FullStockReconcilePhases.Verify)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await FullStockReconcileRuns.StopWaitingWorkAsync(db, run, now, cancellationToken);
            await FullStockReconcileNightly.CancelComparisonsAsync(db, run, now, cancellationToken, configuration);
            if (run.Status == FullStockReconcilePolicy.Paused && run.PausedAt is { } pausedAt) run.PausedSeconds += (int)Math.Max(0, (now - pausedAt).TotalSeconds);
            run.Status = FullStockReconcilePolicy.Running; run.PauseReason = null; run.PausedAt = null;
            await FullStockReconcileNightly.EndProofAsync(db, run, connection, NightlyReconcileOutcomes.NotProvenEnded, now, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return ServiceResult<FullStockReconcileRunView>.Ok(await ViewAsync(run, now, cancellationToken));
        }
        await FullStockReconcileRuns.CancelRunAsync(db, run, connection, FullStockReconcilePolicy.EndedReason, now, cancellationToken);
        return ServiceResult<FullStockReconcileRunView>.Ok(await ViewAsync(run, now, cancellationToken));
    }

    // Eksikleri Gönder: a run that ended Eksik Bitti starts one new run for exactly its unsent offers, in the mode the first
    // run was started with (a stock-only run's offers go stock only). A repeat finds the recovery run already started.
    // The missing offers' summary, as Başlat shows its own; of a scheduled run with prices, how many prices stay held.
    public async Task<ServiceResult<FullStockReconcileMissingPreview>> MissingPreviewAsync(Guid tenantId, Guid runId, CancellationToken cancellationToken)
    {
        var run = await db.FullStockReconcileRuns.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == runId, cancellationToken);
        if (run is null) return ServiceResult<FullStockReconcileMissingPreview>.Fail("RESOURCE_NOT_FOUND", "Stok ve fiyat kontrolü bulunamadı.", 404);
        if (run.Status is not (FullStockReconcilePolicy.Incomplete or FullStockReconcilePolicy.Completed)) return ServiceResult<FullStockReconcileMissingPreview>
            .Fail("FULL_STOCK_RECONCILE_NOT_INCOMPLETE", "Yalnız eksik biten bir kontrolün eksikleri gösterilir.", 409);
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == run.ConnectionId, cancellationToken);
        if (connection is null) return ServiceResult<FullStockReconcileMissingPreview>.Fail("RESOURCE_NOT_FOUND", "Bağlantı bulunamadı.", 404);
        // Counted now, from the plan and every result since: what a recovery already sent is not sent again.
        var unsent = await FullStockReconcileRuns.UnsentDetailAsync(db, run, cancellationToken, connection.PlatformCode);
        var plan = await FullStockReconcileRuns.PlanAsync(db, tenantId, connection, cancellationToken, unsent.Variants);
        var summary = Summary(connection, plan, run.BatchSize, null);
        var scheduled = FullStockReconcileRuns.NightlyPriceRules(run) && run.PriceMode == FullStockReconcilePolicy.StockPriceMode;
        var held = scheduled ? KeptHeld(run, plan).Count : 0;
        var preview = new FullStockReconcilePreview(FullStockReconcilePolicy.Warning, summary.ToSend, summary.Zero,
            FullStockReconcilePolicy.ConfirmText(summary.ToSend, summary.Zero, summary.PriceUp, summary.PriceDown, summary.PriceUnknown), [summary]);
        return ServiceResult<FullStockReconcileMissingPreview>.Ok(new(preview, run.PriceMode, scheduled, held, unsent.Refused, unsent.Refusals));
    }

    // Of a scheduled run with prices: the missing offers whose price its guard held (a first-ever price an older run held goes).
    private static HashSet<Guid> KeptHeld(FullStockReconcileRun run, FullStockReconcileRuns.Plan plan)
    {
        if (run.PriceHeldReason != FullStockReconcilePolicy.GuardHeld) return [];
        var planned = plan.Lines.Select(line => line.VariantId).ToHashSet();
        return FullStockReconcileRuns.HeldPrices(run).Where(planned.Contains).ToHashSet();
    }

    public async Task<ServiceResult<FullStockReconcileRunView>> SendMissingAsync(Guid tenantId, Guid? actorUserId, Guid runId, FullStockReconcileMissingCommand command, string correlationId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await FullStockReconcileRuns.LockTenantAsync(db, tenantId, cancellationToken);
        var run = await db.FullStockReconcileRuns.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == runId, cancellationToken);
        if (run is null) return ServiceResult<FullStockReconcileRunView>.Fail("RESOURCE_NOT_FOUND", "Stok ve fiyat kontrolü bulunamadı.", 404);
        if (run.Status is not (FullStockReconcilePolicy.Incomplete or FullStockReconcilePolicy.Completed)) return ServiceResult<FullStockReconcileRunView>
            .Fail("FULL_STOCK_RECONCILE_NOT_INCOMPLETE", "Yalnız eksik biten bir kontrolün eksikleri gönderilir.", 409);
        // A recovery still open blocks a second one (one open run per connection, below); once it has ended, the button works
        // again and sends only what is still missing.
        var target = (await TargetsAsync(tenantId, [run.ConnectionId], cancellationToken)).SingleOrDefault();
        if (target is null) return ServiceResult<FullStockReconcileRunView>.Fail("RESOURCE_NOT_FOUND", "Bağlantı bulunamadı.", 404);
        if (target.SkipReason is { } skip) return ServiceResult<FullStockReconcileRunView>.Fail("FULL_STOCK_RECONCILE_NOT_ELIGIBLE", skip, 409);
        if (await db.FullStockReconcileRuns.AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == run.ConnectionId && (x.Status == FullStockReconcilePolicy.Running || x.Status == FullStockReconcilePolicy.Paused), cancellationToken))
            return ServiceResult<FullStockReconcileRunView>.Fail(FullStockReconcilePolicy.AlreadyRunningCode, FullStockReconcilePolicy.AlreadyRunningMessage, 409);
        var unsent = await FullStockReconcileRuns.UnsentAsync(db, run, cancellationToken, target.Connection.PlatformCode);
        if (unsent.Count == 0) return ServiceResult<FullStockReconcileRunView>.Fail(FullStockReconcilePolicy.NothingToSendCode, "Eksik teklif kalmadı; hepsi başarıyla gönderildi.", 422);
        var plan = await FullStockReconcileRuns.PlanAsync(db, tenantId, target.Connection, cancellationToken, unsent);
        if (plan.Units.Count == 0) return ServiceResult<FullStockReconcileRunView>.Fail(FullStockReconcilePolicy.NothingToSendCode, "Eksik tekliflerden gönderilecek bağlı teklif kalmadı.", 422);
        // A scheduled run's recovery keeps its price rules unless the owner sends the held prices too in the summary: the
        // prices it held stay held (stock only) and the run checks them again at send time, as a scheduled run does.
        var keepHeld = FullStockReconcileRuns.NightlyPriceRules(run) && run.PriceMode == FullStockReconcilePolicy.StockPriceMode && !command.SendHeldPrices;
        var held = keepHeld ? KeptHeld(run, plan) : null;
        var recovery = FullStockReconcileRuns.NewRun(tenantId, run.ConnectionId, plan, keepHeld ? FullStockReconcilePolicy.ScheduledTrigger
            : FullStockReconcilePolicy.ManualTrigger, actorUserId, $"{FullStockReconcilePolicy.MissingRequestPrefix}{run.Id:N}", run.BatchSize, now,
            run.PriceMode,
            heldPrices: held, heldReason: held is { Count: > 0 } ? FullStockReconcilePolicy.GuardHeld : null);
        db.FullStockReconcileRuns.Add(recovery);
        run.RecoveryRunId = recovery.Id; run.UpdatedAt = now; run.BumpVersion();
        await FullStockReconcileRuns.QueueRoundAsync(db, recovery, correlationId, now, now, null, cancellationToken);
        Audit(tenantId, actorUserId, run.ConnectionId, $"Eksikleri Gönder: {plan.Lines.Count} teklif.", correlationId, now);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ServiceResult<FullStockReconcileRunView>.Ok(await ViewAsync(recovery, now, cancellationToken));
    }

    public Task<ServiceResult<FullStockReconcileRunView>> ResumeAsync(Guid tenantId, Guid? actorUserId, Guid runId, string correlationId, CancellationToken cancellationToken) =>
        AnswerChangedAsync(() => ResumeCoreAsync(tenantId, actorUserId, runId, correlationId, cancellationToken));

    private async Task<ServiceResult<FullStockReconcileRunView>> ResumeCoreAsync(Guid tenantId, Guid? actorUserId, Guid runId, string correlationId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var run = await db.FullStockReconcileRuns.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == runId, cancellationToken);
        if (run is null) return ServiceResult<FullStockReconcileRunView>.Fail("RESOURCE_NOT_FOUND", "Stok ve fiyat kontrolü bulunamadı.", 404);
        if (run.Status != FullStockReconcilePolicy.Paused) return ServiceResult<FullStockReconcileRunView>.Fail("FULL_STOCK_RECONCILE_NOT_PAUSED", "Yalnız duraklatılmış bir kontrol sürdürülebilir.", 409);
        // Devam Et goes through the same checks as Başlat: a connection still not eligible stays paused.
        var target = (await TargetsAsync(tenantId, [run.ConnectionId], cancellationToken)).SingleOrDefault();
        if (target?.SkipReason is { } skip) return ServiceResult<FullStockReconcileRunView>.Fail("FULL_STOCK_RECONCILE_NOT_ELIGIBLE", skip, 409);
        // Devam Et in READ reads the store from the start: outside the installation's own workspace not within an hour of the read it drops.
        var readAgain = run.Mode != FullStockReconcileModes.Full && run.Phase == FullStockReconcilePhases.Read;
        if (readAgain && run.ReadComparisonRunId is not null && actorUserId is not null && (run.PhaseChangedAt ?? run.CreatedAt) + ManualReadWait.Slow - now is { Ticks: > 0 } left
            && !await HostWorkspace.IsHostAsync(db, tenantId, cancellationToken))
            return ServiceResult<FullStockReconcileRunView>.Fail(ManualReadWait.Code, ManualReadWait.ControlMessage(target?.Connection.DisplayName ?? "Mağaza", left), 409);
        // Devam Et makes a deep run the owner's: one with paused time is one he resumed, and the sweep never ends it (ResumedByOwner).
        run.PausedSeconds += (int)Math.Max(1, (now - (run.PausedAt ?? now)).TotalSeconds);
        run.Status = FullStockReconcilePolicy.Running; run.PauseReason = null; run.PausedAt = null; run.UpdatedAt = now; run.BumpVersion();
        // Plan §1.2: Devam Et in READ starts a new read (the stopped one is stale) with a fresh deadline.
        if (readAgain) { run.ReadComparisonRunId = null; run.PhaseChangedAt = now; }
        await FullStockReconcileRuns.QueueRoundAsync(db, run, correlationId, now, now, null, cancellationToken);
        Audit(tenantId, actorUserId, run.ConnectionId, $"Sürdürüldü: {run.ProcessedCount}/{run.PlannedCount}.", correlationId, now);
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<FullStockReconcileRunView>.Ok(await ViewAsync(run, now, cancellationToken));
    }

    private async Task<FullStockReconcileRunView> ViewAsync(FullStockReconcileRun run, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == run.TenantId && x.Id == run.ConnectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken) ?? "";
        return FullStockReconcileRuns.View(run, now, FullStockReconcileRuns.MinutesPerBatch(configuration, platformCode));
    }

    public async Task<ServiceResult<FullStockReconcileScheduleView>> SetScheduleAsync(Guid tenantId, Guid? actorUserId, Guid connectionId, FullStockReconcileScheduleCommand command, CancellationToken cancellationToken)
    {
        var frequency = command.Frequency?.Trim().ToUpperInvariant() ?? "";
        if (!FullStockReconcilePolicy.Frequencies.Contains(frequency)) return ServiceResult<FullStockReconcileScheduleView>.Fail("VALIDATION_FAILED", FullStockReconcilePolicy.FrequencyRefused, 422);
        if (command.Hour is < 0 or > 23 || command.Minute is < 0 or > 59 || command.DayOfWeek is < 0 or > 6) return ServiceResult<FullStockReconcileScheduleView>.Fail("VALIDATION_FAILED", "Saat 0-23, dakika 0-59, gün 0-6 olmalıdır.", 422);
        var mode = command.Mode is null ? null : FullStockReconcileModes.Parse(command.Mode);
        if (command.Mode is not null && mode is null) return ServiceResult<FullStockReconcileScheduleView>.Fail("VALIDATION_FAILED", "Yöntem Tam Gönderim, Gölge ya da Yalnız Farkı Gönder olmalıdır.", 422);
        var platformCode = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == connectionId && FullStockReconcileRuns.Platforms.Contains(x.PlatformCode)
                && x.Status != "DELETED")
            .Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        if (platformCode is null)
            return ServiceResult<FullStockReconcileScheduleView>.Fail("RESOURCE_NOT_FOUND", "Bağlantı bulunamadı.", 404);
        if (mode is not null && !FullStockReconcileModes.Allowed(platformCode, mode))
            return ServiceResult<FullStockReconcileScheduleView>.Fail("VALIDATION_FAILED", FullStockReconcileModes.PttAvmDiffRefused, 422);
        var now = timeProvider.GetUtcNow();
        var row = await db.FullStockReconcileSchedules.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId, cancellationToken);
        // The pace and the way of the control are the installation's to give (plan 5.4): outside its own workspace a save switches it on or off
        // and moves its hour and day. Switched on again it is what it was closed with.
        if (!await HostWorkspace.IsHostAsync(db, tenantId, cancellationToken))
        {
            var package = row is null ? await WorkspaceReadPaces.FullStockAsync(db, tenantId, platformCode, cancellationToken) : null;
            var given = FullStockReconcilePolicy.GivenPace(row, package?.Frequency, package?.CycleMode);
            if (frequency != FullStockReconcilePolicy.Off && frequency != given.Frequency || mode is not null && mode != given.Mode
                || frequency != FullStockReconcilePolicy.Off && command.CycleMode is not null && FullStockReconcileModes.ParseCycle(command.CycleMode) != given.CycleMode)
                return ServiceResult<FullStockReconcileScheduleView>.Fail(ConnectionSyncPolicies.CadenceLockedCode, FullStockReconcilePolicy.PaceLockedMessage, 403);
            command = command with { CycleMode = given.CycleMode };
        }
        // Sub-daily (plan of 5 Dec 2026, S1): never on PTT AVM; its hourly cycles have their own method (CycleMode: SHADOW or
        // DIFF, never FULL), the one sent, else the stored one, else SHADOW. The deep run keeps Mode. Not sub-daily: none.
        string? cycleMode = null;
        if (FullStockReconcilePolicy.SubDaily(frequency))
        {
            cycleMode = command.CycleMode is null ? FullStockReconcileModes.ParseCycle(row?.CycleMode) ?? FullStockReconcileModes.DefaultCycle : FullStockReconcileModes.ParseCycle(command.CycleMode);
            if (FullStockReconcilePolicy.SubDailyRefusal(platformCode, frequency, cycleMode) is { } refused)
                return ServiceResult<FullStockReconcileScheduleView>.Fail("VALIDATION_FAILED", refused, 422);
        }
        if (row is null)
        {
            row = new FullStockReconcileSchedule { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, Frequency = frequency, Hour = command.Hour, Minute = command.Minute, DayOfWeek = command.DayOfWeek, UpdatedAt = now };
            db.FullStockReconcileSchedules.Add(row);
        }
        else
        {
            // L48-01: a schedule being closed keeps what it was closed with; one saved closed again keeps it, one switched on drops it.
            if (frequency != FullStockReconcilePolicy.Off) (row.ClosedFrequency, row.ClosedCycleMode) = (null, null);
            else if (row.Frequency != FullStockReconcilePolicy.Off) (row.ClosedFrequency, row.ClosedCycleMode) = (row.Frequency, row.CycleMode);
            row.Frequency = frequency; row.Hour = command.Hour; row.Minute = command.Minute; row.DayOfWeek = command.DayOfWeek; row.UpdatedAt = now; row.BumpVersion();
        }
        // The nightly way (plan §6.1): owner and administrators only (the route's role rule), written to the audit log.
        var modeChange = mode is not null && mode != (FullStockReconcileModes.Parse(row.Mode) ?? FullStockReconcileModes.Full) ? $" Yöntem: {FullStockReconcileModes.Label(row.Mode)} → {FullStockReconcileModes.Label(mode)}." : "";
        if (mode is not null) row.Mode = mode;
        if (cycleMode != row.CycleMode)
            modeChange += $" Saatlik Tur Yöntemi: {(row.CycleMode is null ? "yok" : FullStockReconcileModes.CycleLabel(row.CycleMode))} → {(cycleMode is null ? "yok" : FullStockReconcileModes.CycleLabel(cycleMode))}.";
        row.CycleMode = cycleMode;
        // A schedule switched on (or moved) does not start for a slot that has already passed today.
        if (frequency != FullStockReconcilePolicy.Off && FullStockReconcilePolicy.NewestPassedSlot(frequency, command.Hour, command.DayOfWeek, now, command.Minute) is { } passed) row.LastStartedAt = passed;
        Audit(tenantId, actorUserId, connectionId, $"Zamanlama: {frequency} {command.Hour:00}:{command.Minute:00} (gün {command.DayOfWeek}).{modeChange}", "schedule", now);
        await db.SaveChangesAsync(cancellationToken);
        await FullStockReconcileIssues.RefreshScheduleAsync(db, tenantId, connectionId, FullStockReconcileRuns.GlobalWritesEnabled(configuration), cancellationToken);
        return ServiceResult<FullStockReconcileScheduleView>.Ok(ScheduleView(row));
    }

    private void Audit(Guid tenantId, Guid? actorUserId, Guid connectionId, string reason, string correlationId, DateTimeOffset now) =>
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            ActorUserId = actorUserId,
            Action = AuditAction,
            TargetType = "PlatformConnection",
            TargetId = connectionId.ToString("D"),
            Reason = reason.Length > 512 ? reason[..512] : reason,
            CorrelationId = correlationId,
            CreatedAt = now
        });
}
