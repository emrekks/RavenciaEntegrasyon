using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// The owner's side of "Tam Stok Uzlaştırma" (FullStockReconcilePolicy): what a run would send (read only, with the Excel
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
        var runs = (await db.FullStockReconcileRuns.AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.ConnectionId)).OrderByDescending(x => x.CreatedAt).ToListAsync(cancellationToken))
            .GroupBy(x => x.ConnectionId).ToDictionary(group => group.Key, group => group.First());
        var pace = FullStockReconcileRuns.PaceMinutes(configuration);
        return ServiceResult<IReadOnlyList<FullStockReconcileConnectionView>>.Ok(targets.Select(target =>
        {
            var schedule = schedules.TryGetValue(target.Connection.Id, out var row) ? new FullStockReconcileScheduleView(row.Frequency, row.Hour, row.DayOfWeek, row.LastStartedAt, row.Version) : new FullStockReconcileScheduleView(FullStockReconcilePolicy.Off, 3, 1, null, 0);
            return new FullStockReconcileConnectionView(target.Connection.Id, target.Connection.PlatformCode, target.Connection.DisplayName, target.SkipReason is null, schedule,
                runs.TryGetValue(target.Connection.Id, out var run) ? FullStockReconcileRuns.View(run, pace) : null);
        }).ToList());
    }

    public async Task<ServiceResult<FullStockReconcilePreview>> PreviewAsync(Guid tenantId, FullStockReconcileRequest request, CancellationToken cancellationToken)
    {
        var targets = await TargetsAsync(tenantId, request.ConnectionIds, cancellationToken);
        if (targets.Count == 0) return ServiceResult<FullStockReconcilePreview>.Fail("RESOURCE_NOT_FOUND", "Bağlantı bulunamadı.", 404);
        var pace = FullStockReconcileRuns.PaceMinutes(configuration);
        var ids = targets.Select(x => x.Connection.Id).ToArray();
        var active = await db.FullStockReconcileRuns.AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.ConnectionId) && x.Status == FullStockReconcilePolicy.Running)
            .ToDictionaryAsync(x => x.ConnectionId, x => x.Id, cancellationToken);
        var summaries = new List<FullStockReconcileConnectionSummary>();
        foreach (var target in targets)
        {
            var connection = target.Connection;
            var batch = FullStockReconcileRuns.BatchSize(configuration, connection.PlatformCode);
            var priceNote = StockResendPolicy.SendsPrice(connection.PlatformCode) ? FullStockReconcilePolicy.PttAvmPriceNote : FullStockReconcilePolicy.PriceNote;
            if (target.SkipReason is not null)
            {
                summaries.Add(new(connection.Id, connection.PlatformCode, connection.DisplayName, false, target.SkipReason, 0, 0, 0, 0, 0, batch, 0, priceNote, [], active.TryGetValue(connection.Id, out var skippedRun) ? skippedRun : null));
                continue;
            }
            var plan = await FullStockReconcileRuns.PlanAsync(db, tenantId, connection, cancellationToken);
            summaries.Add(new(connection.Id, connection.PlatformCode, connection.DisplayName, true, null, plan.Lines.Count, plan.Zero, plan.Lines.Count - plan.Zero, plan.NeverSent, plan.Units.Count,
                batch, FullStockReconcilePolicy.ExpectedMinutes(plan.Units.Count, batch, pace), priceNote, plan.Excluded, active.TryGetValue(connection.Id, out var runId) ? runId : null));
        }
        var toSend = summaries.Where(x => x.Eligible && x.ActiveRunId is null).Sum(x => x.ToSend);
        var zero = summaries.Where(x => x.Eligible && x.ActiveRunId is null).Sum(x => x.Zero);
        return ServiceResult<FullStockReconcilePreview>.Ok(new(FullStockReconcilePolicy.Warning, toSend, zero, FullStockReconcilePolicy.ConfirmText(toSend, zero), summaries));
    }

    public async Task<ServiceResult<JobExportFile>> ExportPreviewAsync(Guid tenantId, FullStockReconcileRequest request, CancellationToken cancellationToken)
    {
        var targets = (await TargetsAsync(tenantId, request.ConnectionIds, cancellationToken)).Where(x => x.SkipReason is null).ToList();
        var rows = new List<IReadOnlyList<object?>>();
        foreach (var target in targets)
        {
            var plan = await FullStockReconcileRuns.PlanAsync(db, tenantId, target.Connection, cancellationToken);
            foreach (var line in plan.Lines)
                rows.Add([target.Connection.DisplayName, line.Sku, line.ModelCode, (double)line.Available, (double)line.SafetyStock, (double)line.Quantity, line.SalePrice is null ? null : (double)line.SalePrice,
                    line.LastSentQuantity is null ? null : (double)line.LastSentQuantity, line.LastSentAt?.ToOffset(TurkeyClock.Offset).ToString("dd.MM.yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture) ?? "hiç gönderilmedi"]);
        }
        var file = await JobExportWorkbook.WriteAsync("Tam Stok Uzlaştırma",
            ["Mağaza", "Varyant Kodu", "Model Kodu", "Panelde Kullanılabilir", "Güvenlik Stoğu", "Gönderilecek Stok", "Gönderilecek Fiyat (PttAVM)", "Son Gönderilen Stok", "Son Gönderim"],
            [22, 26, 18, 14, 12, 14, 16, 14, 18], Rows(rows), cancellationToken);
        return ServiceResult<JobExportFile>.Ok(new($"tam-stok-uzlastirma-{timeProvider.GetUtcNow().ToOffset(TurkeyClock.Offset):yyyyMMdd-HHmm}.xlsx", file));
    }

    private static async IAsyncEnumerable<IReadOnlyList<object?>> Rows(IReadOnlyList<IReadOnlyList<object?>> rows)
    {
        foreach (var row in rows) yield return row;
        await Task.CompletedTask;
    }

    public async Task<ServiceResult<FullStockReconcileStarted>> StartAsync(Guid tenantId, Guid? actorUserId, FullStockReconcileRequest request, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        if (request.ConnectionIds is not { Count: > 0 }) return ServiceResult<FullStockReconcileStarted>.Fail("VALIDATION_FAILED", "En az bir bağlantı seçin.", 422);
        var requestKey = FullStockReconcileRuns.RequestKeyHash(idempotencyKey);
        var now = timeProvider.GetUtcNow();
        var pace = FullStockReconcileRuns.PaceMinutes(configuration);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // One start at a time per tenant: the open-run check and the insert cannot interleave.
        await FullStockReconcileRuns.LockTenantAsync(db, tenantId, cancellationToken);
        var replay = await db.FullStockReconcileRuns.AsNoTracking().Where(x => x.TenantId == tenantId && x.RequestKey == requestKey).ToListAsync(cancellationToken);
        if (replay.Count > 0) return ServiceResult<FullStockReconcileStarted>.Ok(new(replay.Select(run => FullStockReconcileRuns.View(run, pace)).ToList(), [], true));
        var targets = await TargetsAsync(tenantId, request.ConnectionIds, cancellationToken);
        var started = new List<FullStockReconcileRun>();
        var skipped = new List<FullStockReconcileExclusion>();
        foreach (var target in targets)
        {
            var connection = target.Connection;
            if (target.SkipReason is not null) { skipped.Add(new($"{connection.DisplayName}: {target.SkipReason}", 0)); continue; }
            var open = await db.FullStockReconcileRuns.Where(x => x.TenantId == tenantId && x.ConnectionId == connection.Id && (x.Status == FullStockReconcilePolicy.Running || x.Status == FullStockReconcilePolicy.Paused)).ToListAsync(cancellationToken);
            if (open.Any(x => x.Status == FullStockReconcilePolicy.Running)) { skipped.Add(new($"{connection.DisplayName}: {FullStockReconcilePolicy.AlreadyRunningMessage}", 0)); continue; }
            // A paused run gives way to the new one.
            foreach (var paused in open) { paused.Status = FullStockReconcilePolicy.Cancelled; paused.CompletedAt = now; paused.UpdatedAt = now; paused.Version++; }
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
            return ServiceResult<FullStockReconcileStarted>.Fail(code, string.Join(" · ", skipped.Select(x => x.Reason)), code == FullStockReconcilePolicy.AlreadyRunningCode ? 409 : 422);
        }
        foreach (var run in started) Audit(tenantId, actorUserId, run.ConnectionId, $"Başlatıldı: {run.PlannedCount} teklif, {run.ZeroCount} tanesi 0.", correlationId, now);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ServiceResult<FullStockReconcileStarted>.Ok(new(started.Select(run => FullStockReconcileRuns.View(run, pace)).ToList(), skipped, false));
    }

    // Durdur: the owner's own stop pauses the run (Devam Et continues it); its waiting jobs go, a batch being sent finishes.
    public async Task<ServiceResult<FullStockReconcileRunView>> StopAsync(Guid tenantId, Guid? actorUserId, Guid runId, string correlationId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var run = await db.FullStockReconcileRuns.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == runId, cancellationToken);
        if (run is null) return ServiceResult<FullStockReconcileRunView>.Fail("RESOURCE_NOT_FOUND", "Tam stok uzlaştırması bulunamadı.", 404);
        // Scan of 1 Dec 2026 (O-6): a stop of a run that is not running says so instead of answering "done".
        if (run.Status == FullStockReconcilePolicy.Paused) return ServiceResult<FullStockReconcileRunView>.Fail(FullStockReconcilePolicy.AlreadyPausedCode, FullStockReconcilePolicy.AlreadyPausedMessage, 409);
        if (run.Status != FullStockReconcilePolicy.Running) return ServiceResult<FullStockReconcileRunView>.Fail("FULL_STOCK_RECONCILE_NOT_RUNNING", "Bu tam stok uzlaştırması bitmiş ya da iptal edilmiş.", 409);
        run.Status = FullStockReconcilePolicy.Paused; run.PauseReason = FullStockReconcilePolicy.StoppedReason; run.UpdatedAt = now; run.Version++;
        await FullStockReconcileRuns.StopWaitingWorkAsync(db, run, now, cancellationToken);
        Audit(tenantId, actorUserId, run.ConnectionId, $"Durduruldu: {run.ProcessedCount}/{run.PlannedCount}.", correlationId, now);
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<FullStockReconcileRunView>.Ok(FullStockReconcileRuns.View(run, FullStockReconcileRuns.PaceMinutes(configuration)));
    }

    // Çalışmayı Bitir (O-6): the owner ends a running or paused run; it is cancelled with what was sent and what is left, and
    // its one notice. A batch already submitted finishes on its own; one not yet sent is withdrawn.
    public async Task<ServiceResult<FullStockReconcileRunView>> EndAsync(Guid tenantId, Guid? actorUserId, Guid runId, string correlationId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var run = await db.FullStockReconcileRuns.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == runId, cancellationToken);
        if (run is null) return ServiceResult<FullStockReconcileRunView>.Fail("RESOURCE_NOT_FOUND", "Tam stok uzlaştırması bulunamadı.", 404);
        if (run.Status is not (FullStockReconcilePolicy.Running or FullStockReconcilePolicy.Paused)) return ServiceResult<FullStockReconcileRunView>.Fail("FULL_STOCK_RECONCILE_NOT_RUNNING", "Bu tam stok uzlaştırması zaten bitmiş ya da iptal edilmiş.", 409);
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == run.ConnectionId, cancellationToken);
        Audit(tenantId, actorUserId, run.ConnectionId, $"Bitirildi: {run.ProcessedCount}/{run.PlannedCount}.", correlationId, now);
        await FullStockReconcileRuns.CancelRunAsync(db, run, connection, FullStockReconcilePolicy.EndedReason, now, cancellationToken);
        return ServiceResult<FullStockReconcileRunView>.Ok(FullStockReconcileRuns.View(run, FullStockReconcileRuns.PaceMinutes(configuration)));
    }

    public async Task<ServiceResult<FullStockReconcileRunView>> ResumeAsync(Guid tenantId, Guid? actorUserId, Guid runId, string correlationId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var run = await db.FullStockReconcileRuns.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == runId, cancellationToken);
        if (run is null) return ServiceResult<FullStockReconcileRunView>.Fail("RESOURCE_NOT_FOUND", "Tam stok uzlaştırması bulunamadı.", 404);
        if (run.Status != FullStockReconcilePolicy.Paused) return ServiceResult<FullStockReconcileRunView>.Fail("FULL_STOCK_RECONCILE_NOT_PAUSED", "Yalnız duraklatılmış bir uzlaştırma sürdürülebilir.", 409);
        // Devam Et goes through the same checks as Başlat: a connection still not eligible stays paused.
        var target = (await TargetsAsync(tenantId, [run.ConnectionId], cancellationToken)).SingleOrDefault();
        if (target?.SkipReason is { } skip) return ServiceResult<FullStockReconcileRunView>.Fail("FULL_STOCK_RECONCILE_NOT_ELIGIBLE", skip, 409);
        run.Status = FullStockReconcilePolicy.Running; run.PauseReason = null; run.UpdatedAt = now; run.Version++;
        await FullStockReconcileRuns.QueueRoundAsync(db, run, correlationId, now, now, null, cancellationToken);
        Audit(tenantId, actorUserId, run.ConnectionId, $"Sürdürüldü: {run.ProcessedCount}/{run.PlannedCount}.", correlationId, now);
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<FullStockReconcileRunView>.Ok(FullStockReconcileRuns.View(run, FullStockReconcileRuns.PaceMinutes(configuration)));
    }

    public async Task<ServiceResult<FullStockReconcileScheduleView>> SetScheduleAsync(Guid tenantId, Guid? actorUserId, Guid connectionId, FullStockReconcileScheduleCommand command, CancellationToken cancellationToken)
    {
        var frequency = command.Frequency?.Trim().ToUpperInvariant() ?? "";
        if (!FullStockReconcilePolicy.Frequencies.Contains(frequency)) return ServiceResult<FullStockReconcileScheduleView>.Fail("VALIDATION_FAILED", "Sıklık Kapalı, Günde Bir ya da Haftada Bir olmalıdır.", 422);
        if (command.Hour is < 0 or > 23 || command.DayOfWeek is < 0 or > 6) return ServiceResult<FullStockReconcileScheduleView>.Fail("VALIDATION_FAILED", "Saat 0-23, gün 0-6 olmalıdır.", 422);
        if (!await db.PlatformConnections.AnyAsync(x => x.TenantId == tenantId && x.Id == connectionId && FullStockReconcileRuns.Platforms.Contains(x.PlatformCode) && x.Status != "DELETED", cancellationToken))
            return ServiceResult<FullStockReconcileScheduleView>.Fail("RESOURCE_NOT_FOUND", "Bağlantı bulunamadı.", 404);
        var now = timeProvider.GetUtcNow();
        var row = await db.FullStockReconcileSchedules.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId, cancellationToken);
        if (row is null)
        {
            row = new FullStockReconcileSchedule { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, Frequency = frequency, Hour = command.Hour, DayOfWeek = command.DayOfWeek, UpdatedAt = now };
            db.FullStockReconcileSchedules.Add(row);
        }
        else
        {
            row.Frequency = frequency; row.Hour = command.Hour; row.DayOfWeek = command.DayOfWeek; row.UpdatedAt = now; row.Version++;
        }
        // A schedule switched on (or moved) does not start for a slot that has already passed today.
        if (frequency != FullStockReconcilePolicy.Off && FullStockReconcilePolicy.DueSlot(frequency, command.Hour, command.DayOfWeek, null, now) is { } passed) row.LastStartedAt = passed;
        Audit(tenantId, actorUserId, connectionId, $"Zamanlama: {frequency} {command.Hour:00}:00 (gün {command.DayOfWeek}).", "schedule", now);
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<FullStockReconcileScheduleView>.Ok(new(row.Frequency, row.Hour, row.DayOfWeek, row.LastStartedAt, row.Version));
    }

    private void Audit(Guid tenantId, Guid? actorUserId, Guid connectionId, string reason, string correlationId, DateTimeOffset now) =>
        db.AuditLogs.Add(new AuditLog { TenantId = tenantId, ActorUserId = actorUserId, Action = AuditAction, TargetType = "PlatformConnection", TargetId = connectionId.ToString("D"), Reason = reason.Length > 512 ? reason[..512] : reason, CorrelationId = correlationId, CreatedAt = now });
}
