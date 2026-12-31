using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Imports;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// İşlem Takibi › Pazaryeri Karşılaştırması: the start window's choices, the start (one run and one background job per
// chosen marketplace, only by the owner's action), the runs and a run's stored result. Tenant-scoped on every query; the
// start writes only the run and its job, never anything a marketplace or the panel's stock would see.
public sealed class MarketplaceComparisonService(AppDbContext db, TimeProvider timeProvider, Microsoft.Extensions.Configuration.IConfiguration? configuration = null) : IMarketplaceComparisonService
{
    private readonly MarketplaceComparisonRetention.Settings retention = MarketplaceComparisonRetention.Read(configuration);

    private static readonly string[] DefaultOutcomes = [MarketplaceComparisonOutcomes.Different, MarketplaceComparisonOutcomes.Skipped,
        MarketplaceComparisonOutcomes.Unreadable, MarketplaceComparisonOutcomes.PassiveOffer, MarketplaceComparisonOutcomes.SecondListing,
        MarketplaceComparisonOutcomes.NotApproved, MarketplaceComparisonOutcomes.Unmatched, MarketplaceComparisonOutcomes.Missing];

    public async Task<IReadOnlyList<MarketplaceComparisonConnectionOption>> OptionsAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var connections = await ActiveConnections(tenantId).ToListAsync(cancellationToken);
        var open = await OpenRunConnectionsAsync(tenantId, cancellationToken);
        return connections.Select(connection => new MarketplaceComparisonConnectionOption(connection.Id, connection.DisplayName, connection.PlatformCode,
            MarketplaceComparisonFields.All.Select(field => MarketplaceComparisonFields.Unavailable(connection.PlatformCode, field) is { } reason
                ? new MarketplaceComparisonFieldOption(field, MarketplaceComparisonFields.Label(field), false, reason)
                : new MarketplaceComparisonFieldOption(field, MarketplaceComparisonFields.Label(field), true, null)).ToList(),
            open.Contains(connection.Id))).ToList();
    }

    public async Task<ServiceResult<MarketplaceComparisonStarted>> StartAsync(Guid tenantId, Guid? userId, StartMarketplaceComparisonCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        var connectionIds = (command.ConnectionIds ?? []).Distinct().ToArray();
        var fields = (command.Fields ?? []).Select(field => field.Trim().ToUpperInvariant()).Where(field => field.Length > 0).Distinct().ToArray();
        if (connectionIds.Length == 0) return Invalid("connectionIds", "En az bir pazaryeri seçin.");
        if (fields.Length == 0) return Invalid("fields", "Karşılaştırılacak en az bir alan seçin.");
        if (fields.FirstOrDefault(field => !MarketplaceComparisonFields.All.Contains(field)) is { } unknown) return Invalid("fields", $"'{unknown}' karşılaştırılabilen bir alan değil.");
        // Chosen cards compare their models: every colour card of each.
        var productIds = (command.ProductIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
        Guid[] modelIds = [];
        if (productIds.Length > 0)
        {
            var families = await db.Products.AsNoTracking().Where(x => x.TenantId == tenantId && productIds.Contains(x.Id)).Select(x => x.FamilyId).ToListAsync(cancellationToken);
            if (families.Count != productIds.Length || families.Any(x => x is null)) return Invalid("productIds", "Seçilen ürünlerden biri bulunamadı ya da bir modele bağlı değil.");
            modelIds = families.Select(x => x!.Value).Distinct().ToArray();
            if (modelIds.Length > MarketplaceComparisonPolicy.MaxScopeModels) return Invalid("productIds", $"Bir karşılaştırma en fazla {MarketplaceComparisonPolicy.MaxScopeModels} model alır.");
        }
        var connections = await ActiveConnections(tenantId).Where(x => connectionIds.Contains(x.Id)).ToListAsync(cancellationToken);
        if (connections.Count != connectionIds.Length) return ServiceResult<MarketplaceComparisonStarted>.Fail("RESOURCE_NOT_FOUND", "Seçilen pazaryeri bağlantılarından biri bulunamadı ya da etkin değil.", 404);
        foreach (var connection in connections)
            if (!fields.Any(field => MarketplaceComparisonFields.Available(connection.PlatformCode, field)))
                return Invalid("fields", $"{connection.DisplayName}: {MarketplaceComparisonFields.UnavailableText}");
        string FieldsOf(PlatformConnection connection) => string.Join(',', fields.Where(field => MarketplaceComparisonFields.Available(connection.PlatformCode, field)));
        // A repeat of the same request (the same idempotency key) answers the runs it started; other stores, fields or models under the key are another request.
        var batchId = BatchIdOf(tenantId, idempotencyKey);
        var repeated = await db.MarketplaceComparisonRuns.AsNoTracking().Where(x => x.TenantId == tenantId && x.BatchId == batchId).ToListAsync(cancellationToken);
        if (repeated.Count > 0 && (repeated.Count != connections.Count || repeated.Any(run => connections.Find(x => x.Id == run.ConnectionId) is not { } connection || run.Fields != FieldsOf(connection)
            || !modelIds.ToHashSet().SetEquals((run.ScopeModelIds ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Guid.Parse)))))
            return SalesResults.KeyConflict<MarketplaceComparisonStarted>("karşılaştırma");
        if (repeated.Count > 0) return ServiceResult<MarketplaceComparisonStarted>.Ok(new(batchId, await ViewsAsync(tenantId, repeated, cancellationToken)));
        // A run whose job ended without closing it (dead, cancelled from the job list, or purged) is closed first.
        await CloseEndedRunsAsync(tenantId, cancellationToken);
        var open = await OpenRunConnectionsAsync(tenantId, cancellationToken);
        if (connections.FirstOrDefault(connection => open.Contains(connection.Id)) is { } busy)
            return ServiceResult<MarketplaceComparisonStarted>.Fail("MARKETPLACE_COMPARISON_RUNNING", $"{busy.DisplayName} için bir karşılaştırma zaten sürüyor; bitmesini bekleyin ya da durdurun.", 409);

        var now = timeProvider.GetUtcNow().ToUniversalTime();
        // A comparison reads the whole store, one of chosen models too: outside the installation's own workspace an hour lies between two
        // (ManualReadWait). One that failed or was stopped and the nightly control's own read do not count.
        if (userId is not null && !await HostWorkspace.IsHostAsync(db, tenantId, cancellationToken))
        {
            var since = now - ManualReadWait.Slow;
            var last = await db.MarketplaceComparisonRuns.AsNoTracking().Where(x => x.TenantId == tenantId && connectionIds.Contains(x.ConnectionId) && x.RequestedByUserId != null
                    && x.Status == MarketplaceComparisonStatuses.Completed && x.CreatedAt > since)
                .OrderByDescending(x => x.CreatedAt).Select(x => new { x.ConnectionId, x.CreatedAt }).FirstOrDefaultAsync(cancellationToken);
            if (last is not null)
                return ServiceResult<MarketplaceComparisonStarted>.Fail(ManualReadWait.Code, ManualReadWait.Message(connections.Find(x => x.Id == last.ConnectionId)!.DisplayName, last.CreatedAt - since), 409);
        }
        var runs = new List<MarketplaceComparisonRun>();
        foreach (var connection in connections)
        {
            var runId = Guid.CreateVersion7();
            var enqueued = await JobEnqueuer.EnqueueAsync(db, new IntegrationJobRequest(tenantId, connection.Id, MarketplaceJobTypes.MarketplaceComparison,
                JsonSerializer.Serialize(new MarketplaceComparisonJob.Payload(runId), new JsonSerializerOptions(JsonSerializerDefaults.Web)), $"comparison:{runId:N}", correlationId, now)
            {
                Priority = JobPriorityPolicy.For(MarketplaceJobTypes.MarketplaceComparison, userInitiated: false),
                TriggerType = MarketplaceComparisonPolicy.Trigger,
                CreatedAt = now
            }, JobDedupPolicy.ReuseAnyWithKey, cancellationToken);
            var comparison = new MarketplaceComparisonRun
            {
                Id = runId,
                TenantId = tenantId,
                ConnectionId = connection.Id,
                BatchId = batchId,
                RequestedByUserId = userId,
                Scope = modelIds.Length > 0 ? MarketplaceComparisonPolicy.ScopeModels : MarketplaceComparisonPolicy.ScopeAll,
                ScopeModelIds = modelIds.Length > 0 ? string.Join(',', modelIds.Select(id => id.ToString("N"))) : null,
                Fields = FieldsOf(connection),
                Status = MarketplaceComparisonStatuses.Pending,
                JobId = enqueued.JobId,
                CreatedAt = now,
                Version = 1
            };
            db.MarketplaceComparisonRuns.Add(comparison);
            runs.Add(comparison);
        }
        try { await db.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateException exception) when (exception.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            // Another start of the same connection won the race (ux_marketplace_comparison_runs_open).
            return ServiceResult<MarketplaceComparisonStarted>.Fail("MARKETPLACE_COMPARISON_RUNNING", "Bu pazaryeri için bir karşılaştırma zaten sürüyor; bitmesini bekleyin ya da durdurun.", 409);
        }
        return ServiceResult<MarketplaceComparisonStarted>.Ok(new(batchId, await ViewsAsync(tenantId, runs, cancellationToken)));
    }

    // The history a connection shows beside its newest run (owner, 25 Dec 2026: "Son 7 Gün"): every run of the owner's own the
    // retention keeps, and the reads of the stock and price check (the night's read and its proof, an hourly cycle's read) and
    // of the late offers' prices (LateOfferPrices) of the last seven days; the retention keeps their summaries for 30. Paged, because hourly checks make some 170 in that time.
    public static readonly TimeSpan CheckHistory = TimeSpan.FromDays(7);

    private IQueryable<MarketplaceComparisonRun> History(Guid tenantId, Guid connectionId, Guid newestId)
    {
        var since = (timeProvider.GetUtcNow() - CheckHistory).ToUniversalTime();
        return db.MarketplaceComparisonRuns.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Id != newestId
            && (x.CreatedAt >= since || x.Purpose == null || x.Purpose != MarketplaceComparisonPurposes.NightlyRead && x.Purpose != MarketplaceComparisonPurposes.NightlyVerify
                && x.Purpose != MarketplaceComparisonPurposes.OfferPrices));
    }

    private Task<MarketplaceComparisonRun?> NewestAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        db.MarketplaceComparisonRuns.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId)
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).FirstOrDefaultAsync(cancellationToken);

    // The list: each connection's newest run, whatever its age, with how many older ones its history holds.
    public async Task<IReadOnlyList<MarketplaceComparisonRunView>> RunsAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var runs = new List<MarketplaceComparisonRun>();
        var older = new Dictionary<Guid, int>();
        foreach (var connectionId in await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => x.Id).ToListAsync(cancellationToken))
        {
            if (await NewestAsync(tenantId, connectionId, cancellationToken) is not { } newest) continue;
            runs.Add(newest);
            older[newest.Id] = await History(tenantId, connectionId, newest.Id).CountAsync(cancellationToken);
        }
        var views = await ViewsAsync(tenantId, [.. runs.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)], cancellationToken);
        return [.. views.Select(view => view with { HistoryCount = older[view.Id] })];
    }

    public async Task<MarketplaceComparisonRunPage> HistoryAsync(Guid tenantId, Guid connectionId, int page, int pageSize, CancellationToken cancellationToken)
    {
        if (await NewestAsync(tenantId, connectionId, cancellationToken) is not { } newest) return new([], page, pageSize, 0);
        var history = History(tenantId, connectionId, newest.Id);
        var total = await history.CountAsync(cancellationToken);
        var runs = await history.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken);
        return new(await ViewsAsync(tenantId, runs, cancellationToken), page, pageSize, total);
    }

    public async Task<ServiceResult<MarketplaceComparisonRunView>> RunAsync(Guid tenantId, Guid runId, CancellationToken cancellationToken)
    {
        var comparison = await db.MarketplaceComparisonRuns.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == runId, cancellationToken);
        return comparison is null ? NotFound<MarketplaceComparisonRunView>() : ServiceResult<MarketplaceComparisonRunView>.Ok((await ViewsAsync(tenantId, [comparison], cancellationToken))[0]);
    }

    // Durdur: the job ends at its next page; a run still waiting for its job ends now.
    public async Task<ServiceResult<MarketplaceComparisonRunView>> CancelAsync(Guid tenantId, Guid runId, CancellationToken cancellationToken)
    {
        var comparison = await db.MarketplaceComparisonRuns.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == runId, cancellationToken);
        if (comparison is null) return NotFound<MarketplaceComparisonRunView>();
        if (MarketplaceComparisonStatuses.Open(comparison.Status))
        {
            // Waiting for its job, or its job already ended (dead, cancelled, purged): nothing will close it, so it closes now.
            var jobEnded = comparison.JobId is { } jobId && (await EndedJobsAsync(tenantId, [jobId], cancellationToken)).Contains(jobId);
            if (comparison.Status == MarketplaceComparisonStatuses.Pending || jobEnded)
            {
                comparison.CancelRequested = true;
                try { await CloseAsync(comparison, MarketplaceComparisonStatuses.Cancelled, null, cancellationToken); }
                catch (DbUpdateConcurrencyException)
                {
                    // Its job took the run in the meantime (scan D-3): the flag is set as for a running run, and the job
                    // closes it at its next page.
                    db.ChangeTracker.Clear();
                    await db.MarketplaceComparisonRuns.Where(x => x.TenantId == tenantId && x.Id == runId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.CancelRequested, true), cancellationToken);
                    comparison = await db.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.Id == runId, cancellationToken);
                }
            }
            else
            {
                // A running job reads the flag between pages and closes the run itself. Set without the run's version: the
                // job holds the row and saves its progress by that version.
                await db.MarketplaceComparisonRuns.Where(x => x.TenantId == tenantId && x.Id == runId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.CancelRequested, true), cancellationToken);
                comparison.CancelRequested = true;
            }
        }
        return ServiceResult<MarketplaceComparisonRunView>.Ok((await ViewsAsync(tenantId, [comparison], cancellationToken))[0]);
    }

    public async Task<ServiceResult<MarketplaceComparisonRowPage>> RowsAsync(Guid tenantId, Guid runId, MarketplaceComparisonRowQuery query, int page, int pageSize, CancellationToken cancellationToken)
    {
        if (!await db.MarketplaceComparisonRuns.AnyAsync(x => x.TenantId == tenantId && x.Id == runId, cancellationToken)) return NotFound<MarketplaceComparisonRowPage>();
        var rows = Rows(tenantId, runId, query);
        var total = await rows.CountAsync(cancellationToken);
        var items = await Ordered(rows).Skip((Math.Max(1, page) - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken);
        return ServiceResult<MarketplaceComparisonRowPage>.Ok(new(items.Select(View).ToList(), page, pageSize, total));
    }

    // The rows grouped by model and colour (at most GroupedRowLimit rows of the run are read; Truncated says so).
    public const int GroupedRowLimit = 50_000;

    public async Task<ServiceResult<MarketplaceComparisonGroups>> GroupsAsync(Guid tenantId, Guid runId, MarketplaceComparisonRowQuery query, CancellationToken cancellationToken)
    {
        if (!await db.MarketplaceComparisonRuns.AnyAsync(x => x.TenantId == tenantId && x.Id == runId, cancellationToken)) return NotFound<MarketplaceComparisonGroups>();
        return ServiceResult<MarketplaceComparisonGroups>.Ok(await GroupedAsync(tenantId, runId, query, cancellationToken));
    }

    private async Task<MarketplaceComparisonGroups> GroupedAsync(Guid tenantId, Guid runId, MarketplaceComparisonRowQuery query, CancellationToken cancellationToken)
    {
        // Every row of the run (the group counts and totals cover them all); the filter decides which are listed.
        var all = await db.MarketplaceComparisonRows.AsNoTracking().Where(x => x.TenantId == tenantId && x.RunId == runId).OrderBy(x => x.Id).Take(GroupedRowLimit + 1).ToListAsync(cancellationToken);
        var truncated = all.Count > GroupedRowLimit;
        var keep = (await Rows(tenantId, runId, query).Select(x => x.Id).ToListAsync(cancellationToken)).ToHashSet();
        return MarketplaceComparisonGrouping.Group(all.Take(GroupedRowLimit).Select(View).ToList(), row => keep.Contains(row.Id), truncated);
    }

    public async Task<ServiceResult<MarketplaceComparisonExport>> ExportAsync(Guid tenantId, Guid runId, MarketplaceComparisonRowQuery query, CancellationToken cancellationToken)
    {
        var comparison = await db.MarketplaceComparisonRuns.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == runId, cancellationToken);
        if (comparison is null) return NotFound<MarketplaceComparisonExport>();
        // The same order as the grouped list: model, colour, size.
        var rows = MarketplaceComparisonGrouping.Ordered(await GroupedAsync(tenantId, runId, query, cancellationToken)).ToList();
        // Each compared field gets its panel and marketplace columns (the stock with its difference), in the start window's order.
        var fields = MarketplaceComparisonFields.All.Where(field => comparison.Fields.Split(',').Contains(field)).ToList();
        var header = new List<object?> { "Sonuç", "Farklı Alanlar", "Marka", "Model Kodu", "Renk", "Beden", "Stok Kodu", "Barkod", "Ürün" };
        var widths = new List<double> { 24, 20, 16, 16, 14, 10, 18, 16, 36 };
        foreach (var field in fields)
        {
            var label = MarketplaceComparisonFields.Label(field);
            header.AddRange([$"{label} Panel", $"{label} Pazaryeri"]);
            widths.AddRange(field is MarketplaceComparisonFields.Title or MarketplaceComparisonFields.Description ? [36, 36] : [12, 12]);
            if (field == MarketplaceComparisonFields.Stock) { header.Add("Stok Farkı"); widths.Add(10); }
        }
        header.AddRange(["Not", "Pazaryeri Kodu"]);
        widths.AddRange([40, 22]);
        var sheet = new List<IReadOnlyList<object?>> { header };
        foreach (var row in rows)
        {
            var line = new List<object?> { row.Direction == MarketplaceComparisonDirections.MarketplaceOnSale ? MarketplaceComparisonNotes.OnSaleNotInPanel : row.OutcomeLabel,
                string.Join(", ", (row.DifferingFields ?? []).Select(MarketplaceComparisonFields.Label)), row.Brand, row.ModelCode, row.Colour, row.Size, row.Sku, row.Barcode, row.Title };
            foreach (var field in fields)
            {
                var cell = row.Cells?.FirstOrDefault(item => item.Field == field);
                // A row without cells (a second listing, an unmatched or missing one) keeps its stock values.
                var stockOnly = cell is null && field == MarketplaceComparisonFields.Stock;
                line.AddRange([stockOnly ? row.PanelValue : cell?.Panel, stockOnly ? row.MarketplaceValue : cell?.Marketplace]);
                if (field == MarketplaceComparisonFields.Stock) line.Add(row.Difference);
            }
            line.AddRange([row.Note ?? row.Cells?.FirstOrDefault(cell => cell.Note is not null)?.Note, row.ExternalCode]);
            sheet.Add(line);
        }
        var content = SimpleXlsxWriter.Write([new SimpleXlsxSheet("Karşılaştırma", sheet, widths.ToArray())]);
        return ServiceResult<MarketplaceComparisonExport>.Ok(new(content, $"pazaryeri-karsilastirma-{comparison.CreatedAt.ToOffset(TurkeyClock.Offset):yyyyMMdd-HHmm}.xlsx"));
    }

    private IQueryable<PlatformConnection> ActiveConnections(Guid tenantId)
    {
        var marketplaceCodes = PlatformProfile.MarketplaceCodes;
        return db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && (x.Status == "ACTIVE" || x.Status == "VERIFIED") && marketplaceCodes.Contains(x.PlatformCode))
            .OrderBy(x => x.PlatformCode).ThenBy(x => x.DisplayName);
    }

    // The connections with a run still under way: open, and its job not ended (a job that died leaves the run as it was;
    // it no longer blocks a new start and reads as failed).
    private async Task<HashSet<Guid>> OpenRunConnectionsAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var open = await (from comparison in db.MarketplaceComparisonRuns.AsNoTracking()
                          where comparison.TenantId == tenantId && (comparison.Status == MarketplaceComparisonStatuses.Pending || comparison.Status == MarketplaceComparisonStatuses.Running)
                          select new { comparison.ConnectionId, comparison.JobId }).ToListAsync(cancellationToken);
        var ended = await EndedJobsAsync(tenantId, open.Select(x => x.JobId), cancellationToken);
        return open.Where(x => x.JobId is not { } job || !ended.Contains(job)).Select(x => x.ConnectionId).ToHashSet();
    }

    // The jobs that will not run again: in a final state, or gone (the job retention removed it).
    private async Task<HashSet<Guid>> EndedJobsAsync(Guid tenantId, IEnumerable<Guid?> jobIds, CancellationToken cancellationToken)
    {
        var ids = jobIds.Where(x => x is not null).Select(x => x!.Value).Distinct().ToArray();
        if (ids.Length == 0) return [];
        var alive = (await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && ids.Contains(x.Id) && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled))
            .Select(x => x.Id).ToListAsync(cancellationToken)).ToHashSet();
        return ids.Where(id => !alive.Contains(id)).ToHashSet();
    }

    // Closes every open run whose job ended without closing it: failed, "Pazaryerinde Yok" not computed.
    internal async Task CloseEndedRunsAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var open = await db.MarketplaceComparisonRuns
            .Where(x => x.TenantId == tenantId && (x.Status == MarketplaceComparisonStatuses.Pending || x.Status == MarketplaceComparisonStatuses.Running) && x.JobId != null)
            .ToListAsync(cancellationToken);
        if (open.Count == 0) return;
        var ended = await EndedJobsAsync(tenantId, open.Select(x => x.JobId), cancellationToken);
        foreach (var comparison in open.Where(x => ended.Contains(x.JobId!.Value)))
            await CloseAsync(comparison, x => x.CancelRequested ? MarketplaceComparisonStatuses.Cancelled : MarketplaceComparisonStatuses.Failed, DeadRunError, cancellationToken);
    }

    private const string DeadRunError = "İş yarıda kaldı; karşılaştırmayı yeniden başlatın.";

    private Task CloseAsync(MarketplaceComparisonRun comparison, string status, string? error, CancellationToken cancellationToken) =>
        CloseAsync(comparison, _ => status, error, cancellationToken);

    // Closes a run with the counts of the rows it stored; what the marketplace lacks stays unknown (not a complete read).
    private async Task CloseAsync(MarketplaceComparisonRun comparison, Func<MarketplaceComparisonRun, string> status, string? error, CancellationToken cancellationToken)
    {
        await MarketplaceComparisonJob.NotSeenRows(db, comparison.TenantId, comparison.Id).ExecuteDeleteAsync(cancellationToken);
        var counts = await db.MarketplaceComparisonRows.AsNoTracking()
            .Where(x => x.TenantId == comparison.TenantId && x.RunId == comparison.Id)
            .GroupBy(x => x.Outcome).Select(group => new { Outcome = group.Key, Count = group.Count() })
            .ToDictionaryAsync(x => x.Outcome, x => x.Count, cancellationToken);
        var closedAs = status(comparison);
        comparison.Same = counts.GetValueOrDefault(MarketplaceComparisonOutcomes.Same) + await MarketplaceComparisonSameLedger.CountAsync(db, comparison.TenantId, comparison.Id, cancellationToken);
        comparison.Different = counts.GetValueOrDefault(MarketplaceComparisonOutcomes.Different);
        comparison.Skipped = counts.GetValueOrDefault(MarketplaceComparisonOutcomes.Skipped);
        comparison.PassiveOffer = counts.GetValueOrDefault(MarketplaceComparisonOutcomes.PassiveOffer);
        comparison.SecondListing = counts.GetValueOrDefault(MarketplaceComparisonOutcomes.SecondListing);
        comparison.NotApproved = counts.GetValueOrDefault(MarketplaceComparisonOutcomes.NotApproved);
        comparison.Unreadable = counts.GetValueOrDefault(MarketplaceComparisonOutcomes.Unreadable);
        comparison.Unmatched = counts.GetValueOrDefault(MarketplaceComparisonOutcomes.Unmatched);
        comparison.Missing = null;
        comparison.Status = closedAs;
        comparison.Error = closedAs == MarketplaceComparisonStatuses.Failed ? error : null;
        comparison.NextCursor = null;
        comparison.CompletedAt = timeProvider.GetUtcNow().ToUniversalTime();
        comparison.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        // A run that ended makes the connection's history move on (MarketplaceComparisonRetention).
        await MarketplaceComparisonRetention.ApplyAsync(db, retention, timeProvider.GetUtcNow(), comparison.TenantId, comparison.ConnectionId, cancellationToken);
    }


    private async Task<List<MarketplaceComparisonRunView>> ViewsAsync(Guid tenantId, IReadOnlyList<MarketplaceComparisonRun> runs, CancellationToken cancellationToken)
    {
        var connectionIds = runs.Select(x => x.ConnectionId).Distinct().ToArray();
        var names = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && connectionIds.Contains(x.Id))
            .Select(x => new { x.Id, x.DisplayName, x.PlatformCode }).ToDictionaryAsync(x => x.Id, cancellationToken);
        var ended = await EndedJobsAsync(tenantId, runs.Where(x => MarketplaceComparisonStatuses.Open(x.Status)).Select(x => x.JobId), cancellationToken);
        // The previous completed run of the same connection, scope and fields: the change a card shows against it.
        var history = await db.MarketplaceComparisonRuns.AsNoTracking()
            .Where(x => x.TenantId == tenantId && connectionIds.Contains(x.ConnectionId) && x.Status == MarketplaceComparisonStatuses.Completed)
            .ToListAsync(cancellationToken);
        MarketplaceComparisonPreviousRun? PreviousOf(MarketplaceComparisonRun run) => history
            .Where(x => x.ConnectionId == run.ConnectionId && x.Id != run.Id && x.CreatedAt < run.CreatedAt && Comparable(x, run))
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            .Select(x => new MarketplaceComparisonPreviousRun(x.Id, x.CreatedAt, x.Same, x.Different, x.Skipped, x.Unmatched, x.Missing, x.Unreadable, x.PassiveOffer, x.SecondListing, x.NotApproved))
            .FirstOrDefault();
        // PRF-011: a completed read with "same" results and its rows still there, none of them "same" (an hourly check's read:
        // it keeps them beside its rows until its cycle planned, FullStockReconcileHourly.DropSameRowsAsync).
        var sameCounted = runs.Where(x => x.Purpose == MarketplaceComparisonPurposes.NightlyRead && x.Status == MarketplaceComparisonStatuses.Completed && x.Same > 0 && x.RowsPurgedAt == null).Select(x => x.Id).ToArray();
        var sameStored = sameCounted.Length == 0 ? [] : (await db.MarketplaceComparisonRows.AsNoTracking()
            .Where(x => x.TenantId == tenantId && sameCounted.Contains(x.RunId) && x.Outcome == MarketplaceComparisonOutcomes.Same)
            .Select(x => x.RunId).Distinct().ToListAsync(cancellationToken)).ToHashSet();
        if (sameCounted.Length > 0)
            sameStored.UnionWith(await db.MarketplaceComparisonSamePages.AsNoTracking().Where(x => x.TenantId == tenantId && sameCounted.Contains(x.RunId)).Select(x => x.RunId).Distinct().ToListAsync(cancellationToken));
        return runs.Select(x =>
        {
            names.TryGetValue(x.ConnectionId, out var connection);
            // An open run whose job ended without finishing it reads as failed (never as still reading).
            var dead = MarketplaceComparisonStatuses.Open(x.Status) && x.JobId is { } job && ended.Contains(job);
            var status = dead ? MarketplaceComparisonStatuses.Failed : x.Status;
            return new MarketplaceComparisonRunView(x.Id, x.BatchId, x.ConnectionId, connection?.DisplayName ?? "", connection?.PlatformCode ?? "", x.Scope,
                x.Fields.Split(',', StringSplitOptions.RemoveEmptyEntries), status, MarketplaceComparisonPolicy.StatusLabel(status), x.JobId, x.PagesRead, x.TotalListings, x.ListingsRead,
                x.Same, x.Different, x.Unmatched, dead ? null : x.Missing, x.Unreadable, x.Skipped, x.PassiveOffer, x.SecondListing, x.NotApproved, dead ? DeadRunError : x.Error,
                MarketplaceComparisonJob.ScopeOf(x)?.Length ?? 0, x.CancelRequested, x.CreatedAt, x.StartedAt, x.CompletedAt,
                x.RowsPurgedAt is not null, PreviousOf(x), retention.RunsKept, retention.RowsKeptRuns, sameCounted.Contains(x.Id) && !sameStored.Contains(x.Id));
        }).ToList();
    }

    private IQueryable<MarketplaceComparisonRow> Rows(Guid tenantId, Guid runId, MarketplaceComparisonRowQuery query)
    {
        var outcomes = query.Outcomes is { Count: > 0 } given ? given.Select(x => x.Trim().ToUpperInvariant()).ToArray() : DefaultOutcomes;
        var rows = db.MarketplaceComparisonRows.AsNoTracking().Where(x => x.TenantId == tenantId && x.RunId == runId && outcomes.Contains(x.Outcome));
        if (!string.IsNullOrWhiteSpace(query.Field)) { var differing = $",{query.Field.Trim().ToUpperInvariant()},"; rows = rows.Where(x => x.DifferingFields != null && x.DifferingFields.Contains(differing)); }
        if (!string.IsNullOrWhiteSpace(query.Direction)) { var direction = query.Direction.Trim().ToUpperInvariant(); rows = rows.Where(x => x.Direction == direction); }
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = TurkishSearchText.Bounded(query.Search);
            var pattern = $"%{EscapeLike(term)}%";
            var folded = TurkishSearchText.LikePattern(term);
            rows = rows.Where(x => x.Sku != null && EF.Functions.ILike(x.Sku, pattern, "\\") || x.ModelCode != null && EF.Functions.ILike(x.ModelCode, pattern, "\\")
                || x.Barcode != null && EF.Functions.ILike(x.Barcode, pattern, "\\") || x.Title != null && EF.Functions.ILike(TurkishSearchText.Folded(x.Title)!, folded, "\\"));
        }
        return rows;
    }

    // Differences first (the marketplace selling more than the panel holds before the rest), the largest first, then by
    // model and stock code; the id keeps pages stable.
    private static IQueryable<MarketplaceComparisonRow> Ordered(IQueryable<MarketplaceComparisonRow> rows) => rows
        .OrderBy(x => x.Outcome == MarketplaceComparisonOutcomes.Different ? 0 : x.Outcome == MarketplaceComparisonOutcomes.Unreadable ? 1
            : x.Outcome == MarketplaceComparisonOutcomes.Unmatched ? 2 : x.Outcome == MarketplaceComparisonOutcomes.Missing ? 3 : 4)
        .ThenBy(x => x.Direction == MarketplaceComparisonDirections.MarketplaceHigher ? 0 : 1)
        .ThenByDescending(x => x.Difference == null ? 0 : x.Difference < 0 ? -x.Difference : x.Difference)
        .ThenBy(x => x.ModelCode).ThenBy(x => x.Sku).ThenBy(x => x.Id);

    private static MarketplaceComparisonRowView View(MarketplaceComparisonRow row) => new(row.Id, row.Outcome, MarketplaceComparisonPolicy.OutcomeLabel(row.Outcome), row.Field,
        row.Field is null ? null : MarketplaceComparisonFields.Label(row.Field), row.Direction, row.VariantId, row.ProductId, row.ModelCode, row.Sku, row.Barcode, row.Title,
        row.PanelValue, row.MarketplaceValue, row.Difference, row.Note, row.ExternalCode, row.ModelId, row.Brand, row.Colour, row.Size, CellsOf(row.Cells),
        row.DifferingFields?.Split(',', StringSplitOptions.RemoveEmptyEntries));

    private static readonly JsonSerializerOptions CellJson = new(JsonSerializerDefaults.Web);

    private static IReadOnlyList<MarketplaceComparisonCellView>? CellsOf(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<List<MarketplaceComparisonCell>>(json, CellJson)?
                .Select(cell => new MarketplaceComparisonCellView(cell.Field, MarketplaceComparisonFields.Label(cell.Field), cell.Outcome, cell.Panel, cell.Marketplace, cell.Note)).ToList();
        }
        catch (JsonException) { return null; }
    }

    // Two runs compare when they read the same fields of the same products (the same scope and chosen models).
    internal static bool Comparable(MarketplaceComparisonRun left, MarketplaceComparisonRun right) =>
        left.Scope == right.Scope
        && Set(left.Fields).SetEquals(Set(right.Fields))
        && Set(left.ScopeModelIds).SetEquals(Set(right.ScopeModelIds));

    private static HashSet<string> Set(string? list) => (list ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);

    // The same idempotency key gives the same batch (and so the same answer) without a lookup table.
    private static Guid BatchIdOf(Guid tenantId, string idempotencyKey)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"comparison:{tenantId:N}:{idempotencyKey}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    private static ServiceResult<MarketplaceComparisonStarted> Invalid(string field, string message) =>
        ServiceResult<MarketplaceComparisonStarted>.Fail("VALIDATION_FAILED", message, 422, new Dictionary<string, string[]> { [field] = [message] });

    private static ServiceResult<T> NotFound<T>() => ServiceResult<T>.Fail("RESOURCE_NOT_FOUND", "Karşılaştırma bulunamadı.", 404);

    private static string EscapeLike(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
}
