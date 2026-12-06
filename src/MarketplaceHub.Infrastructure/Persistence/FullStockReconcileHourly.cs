using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// "Stok ve Fiyat Kontrolü" more often than once a day (plan of 5 Dec 2026, phase S1): an hourly cycle of a SHADOW or DIFF
// schedule (FullStockReconcileCycles.Hourly). It reads like the nightly run (FullStockReconcileNightly.ReadAsync, with its own
// deadline) and then, in one save:
//   K9: the previous hourly cycle's sends are judged by this read (the nightly proof's classification, final);
//   K2-K6: each different variant is decided (HourlyReconcilePolicy.Decide) from what the send log, the order and return
//       lines, the order read and the earlier cycles' lines say;
//   K7: a read with far fewer listings than the last one, or more differences than the cap, sends nothing;
//   DIFF sends the variants decided "send" through the normal plan (the nightly price rules unchanged) and reads no proof;
//   SHADOW ("Saatlik Gölge") sends nothing and records what it would have sent.
// Only lines of variants the read found different or unknown are written (no "same" lines); the decisions are their outcomes.
internal static class FullStockReconcileHourly
{
    // How many earlier trusted reads K5's streak and K2's previous cycle look at.
    private const int HistoryDepth = 6;

    internal static TimeSpan ReadDeadline(IConfiguration configuration, string platformCode) => HourlyReconcilePolicy.ReadDeadline(platformCode,
        Math.Clamp(configuration.GetValue("MarketplaceSync:FullStockReconcile:Hourly:ReadDeadlineMinutes", HourlyReconcilePolicy.DefaultReadDeadlineMinutes), 2, 120),
        Math.Clamp(configuration.GetValue("MarketplaceSync:FullStockReconcile:Hourly:HepsiburadaReadDeadlineMinutes", HourlyReconcilePolicy.DefaultHepsiburadaReadDeadlineMinutes), 2, 120));

    private static int MaxDiffOffers(IConfiguration configuration) =>
        Math.Clamp(configuration.GetValue("MarketplaceSync:FullStockReconcile:Hourly:MaxDiffOffers", HourlyReconcilePolicy.DefaultMaxDiffOffers), 0, 100_000);

    private static double MaxDiffShare(IConfiguration configuration) =>
        Math.Clamp(configuration.GetValue("MarketplaceSync:FullStockReconcile:Hourly:MaxDiffShare", HourlyReconcilePolicy.DefaultMaxDiffShare), 0, 1);

    private static int MinDiffCap(IConfiguration configuration) =>
        Math.Clamp(configuration.GetValue("MarketplaceSync:FullStockReconcile:Hourly:MinDiffCap", HourlyReconcilePolicy.DefaultMinDiffCap), 0, 100_000);

    // K7: the cycle sends nothing and ends now, saying why (Breaker, and the detail in PauseReason). Never a full send.
    internal static async Task<JobExecutionResult?> StopAsync(AppDbContext db, FullStockReconcileRun run, PlatformConnection? connection, string breaker, string reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        run.Breaker = breaker;
        run.PauseReason = reason.Length > 500 ? reason[..500] : reason;
        FullStockReconcileNightly.SetPhase(run, FullStockReconcilePhases.Done, now);
        // A cycle whose read failed or could not be trusted is one more failed cycle in a row; a cap stop read well.
        if (!HourlyBreakers.ReadTrusted(breaker)) await RecordHealthAsync(db, run, breaker, run.PauseReason, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return await FullStockReconcileRuns.CompleteAsync(db, run, connection, now, cancellationToken);
    }

    // K7's "three failed cycles in a row" through the existing failing-read record: the hourly cycles keep their own sync
    // cursor (HealthCursor); its consecutive failures make the issue sync open the "art arda başarısız" problem record at three
    // (OperationalIssueSync, with its Görüldü rules and bell), and the next trusted read resets it, which closes the record.
    // breaker null: the read was trusted.
    internal const string HealthCursor = "STOCK_CHECK_HOURLY";

    private static async Task RecordHealthAsync(AppDbContext db, FullStockReconcileRun run, string? breaker, string? reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var at = now.ToUniversalTime();
        var cursor = await db.SyncCursors.SingleOrDefaultAsync(x => x.TenantId == run.TenantId && x.ConnectionId == run.ConnectionId && x.ResourceType == HealthCursor, cancellationToken);
        if (cursor is null)
        {
            if (breaker is null) return;
            cursor = new SyncCursor { Id = Guid.CreateVersion7(), TenantId = run.TenantId, ConnectionId = run.ConnectionId, ResourceType = HealthCursor, Version = 1 };
            db.SyncCursors.Add(cursor);
        }
        cursor.LastAttemptAt = at;
        if (breaker is null)
        {
            cursor.LastSuccessAt = at;
            cursor.ConsecutiveFailureCount = 0;
            return;
        }
        cursor.ConsecutiveFailureCount++;
        var error = $"{breaker}: {reason}";
        cursor.LastError = error.Length > 1024 ? error[..1024] : error;
        cursor.LastErrorAt = at;
    }

    private static readonly string[] NotLines = [NightlyReadKinds.Same, MarketplaceComparisonOutcomes.PassiveOffer, MarketplaceComparisonOutcomes.SecondListing, MarketplaceComparisonOutcomes.NotApproved, MarketplaceComparisonOutcomes.Unmatched];

    // The plan of an hourly cycle from its complete read. Null: the run moved to SEND and the caller sends now.
    internal static async Task<JobExecutionResult?> PlanAsync(AppDbContext db, IConfiguration configuration, FullStockReconcileRun run, PlatformConnection connection, MarketplaceComparisonRun comparison, DateTimeOffset now, string correlationId, Guid? roundJobId, CancellationToken cancellationToken)
    {
        var tenantId = run.TenantId;
        var connectionId = run.ConnectionId;
        // The plan, its lines and SEND are one save; lines of a round cut before it are written again.
        if (await db.FullStockReconcileLines.AnyAsync(x => x.TenantId == tenantId && x.RunId == run.Id, cancellationToken))
            await db.FullStockReconcileLines.Where(x => x.TenantId == tenantId && x.RunId == run.Id).ExecuteDeleteAsync(cancellationToken);
        var readStart = comparison.StartedAt ?? comparison.CreatedAt;

        var rows = await FullStockReconcileNightly.ReadRowsAsync(db, tenantId, comparison.Id, cancellationToken);
        var candidates = await CandidatesAsync(db, tenantId, connectionId, cancellationToken);
        var selection = NightlyDiffPolicy.Select(rows, candidates);
        var byVariant = rows.Where(row => row.Outcome != MarketplaceComparisonOutcomes.SecondListing).GroupBy(row => row.VariantId).ToDictionary(group => group.Key, group => group.First());
        NightlyReadCell? Cell(Guid variantId, string field) => byVariant.TryGetValue(variantId, out var row) ? row.Cells.FirstOrDefault(cell => cell.Field == field) : null;
        var different = selection.Choices.Where(choice => choice.Kind == NightlyReadKinds.Different).ToList();
        var diffIds = different.Select(choice => choice.VariantId).ToArray();

        // K7, before anything is judged by this read: far fewer listings than the last read that tripped no breaker (a low read
        // is never its own baseline), or more differences than the cap (the owner decides).
        string? breaker = null;
        string? breakerNote = null;
        var lastListings = await db.FullStockReconcileRuns.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Id != run.Id && x.ListingsRead != null && x.Breaker == null && x.CreatedAt <= run.CreatedAt)
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Select(x => x.ListingsRead).FirstOrDefaultAsync(cancellationToken);
        if (HourlyReconcilePolicy.ListingsDropped(comparison.ListingsRead, lastListings))
        {
            breaker = HourlyBreakers.ListingsDrop;
            breakerNote = $"Okunan ilan {comparison.ListingsRead:N0}, son güvenilir okumada {lastListings:N0}.";
        }
        else if (HourlyReconcilePolicy.OverCap(different.Count, candidates.Count, MaxDiffOffers(configuration), MaxDiffShare(configuration), MinDiffCap(configuration)))
        {
            breaker = HourlyBreakers.DiffCap;
            breakerNote = $"{different.Count:N0} teklifte fark bulundu; tavan {HourlyReconcilePolicy.DiffCap(candidates.Count, MaxDiffOffers(configuration), MaxDiffShare(configuration), MinDiffCap(configuration)):N0}. Bu tur hiçbir şey göndermedi; farklar onayınızı bekliyor.";
        }
        // K9: only a read that tripped no breaker is the proof of what the previous cycle sent; otherwise the proof waits for
        // the next one.
        if (breaker is null) await JudgePreviousAsync(db, run, connection, comparison, now, cancellationToken);

        // The connection's earlier trusted reads, newest first: their lines (K2's previous cycle, K5's proofs).
        var trusted = await db.FullStockReconcileRuns.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Id != run.Id && x.ListingsRead != null && x.CreatedAt <= run.CreatedAt
                && (x.Breaker == null || x.Breaker == HourlyBreakers.DiffCap) && (x.Status == FullStockReconcilePolicy.Completed || x.Status == FullStockReconcilePolicy.Incomplete))
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Select(x => x.Id).Take(HistoryDepth).ToListAsync(cancellationToken);

        var history = trusted.Count == 0 || diffIds.Length == 0 ? [] : await db.FullStockReconcileLines.AsNoTracking()
            .Where(x => x.TenantId == tenantId && trusted.Contains(x.RunId) && diffIds.Contains(x.VariantId))
            .Select(x => new { x.RunId, x.VariantId, x.Outcome, x.PanelStockAtRead, x.MarketStockAtRead, x.PanelSaleAtRead, x.PanelListAtRead }).ToListAsync(cancellationToken);
        var historyBy = history.GroupBy(x => (x.RunId, x.VariantId)).ToDictionary(group => group.Key, group => group.First());
        List<HourlyHistoryLine?> HistoryOf(Guid variantId) => trusted.Select(runId => historyBy.TryGetValue((runId, variantId), out var line)
            ? new HourlyHistoryLine(line.Outcome, line.PanelStockAtRead, line.MarketStockAtRead, line.PanelSaleAtRead, line.PanelListAtRead) : null).ToList();

        // K3: the send log's last row of each different variant and its offer's last confirmed send.
        var windowStart = HourlyReconcilePolicy.InFlightWindowStart(now, readStart).ToUniversalTime();
        var lookback = (now - HourlyReconcilePolicy.UnresolvedLookback).ToUniversalTime();
        var lastLogs = diffIds.Length == 0 ? [] : (await db.PriceStockSendLogs.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && diffIds.Contains(x.VariantId) && x.CreatedAt >= lookback)
                .Select(x => new { x.VariantId, x.CreatedAt, x.Result }).ToListAsync(cancellationToken))
            .GroupBy(x => x.VariantId).ToDictionary(group => group.Key, group => group.OrderBy(x => x.CreatedAt).Last());
        var lastSent = diffIds.Length == 0 ? [] : (await db.ChannelOffers.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && diffIds.Contains(x.VariantId) && x.Status == "ACTIVE")
                .Select(x => new { x.VariantId, x.LastSentAt }).ToListAsync(cancellationToken))
            .GroupBy(x => x.VariantId).ToDictionary(group => group.Key, group => group.Max(x => x.LastSentAt));
        // K2: order activity of the variants from the margin before the read, and whether the order read caught up.
        var activity = diffIds.Length == 0 ? [] : await ActivityAsync(db, tenantId, connectionId, diffIds, readStart - MarketplaceComparisonPolicy.OrderActivityMargin, cancellationToken);
        var readEnd = comparison.CompletedAt ?? now;
        var (readsOrders, fresh) = diffIds.Length == 0 ? (false, false) : await OrderSyncFreshAsync(db, tenantId, connectionId, readStart, readEnd, now, cancellationToken);

        var decisions = new Dictionary<Guid, string>();
        var notes = new Dictionary<Guid, string>();
        var waitsForOrderSync = false;
        foreach (var choice in selection.Choices)
        {
            var variantId = choice.VariantId;
            var panel = Cell(variantId, MarketplaceComparisonFields.Stock)?.Panel;
            var market = Cell(variantId, MarketplaceComparisonFields.Stock)?.Marketplace;
            var facts = new HourlyFacts(false, 0, false, false, false);
            if (choice.Kind == NightlyReadKinds.Different)
            {
                var past = HistoryOf(variantId);
                lastLogs.TryGetValue(variantId, out var log);
                facts = new HourlyFacts(
                    HourlyReconcilePolicy.InFlight(log?.CreatedAt, log?.Result, lastSent.GetValueOrDefault(variantId), windowStart),
                    HourlyReconcilePolicy.NotReflectedStreak(past, panel, Cell(variantId, MarketplaceComparisonFields.SalePrice)?.Panel, Cell(variantId, MarketplaceComparisonFields.ListPrice)?.Panel),
                    fresh, activity.Contains(variantId), HourlyReconcilePolicy.SeenBefore(past.FirstOrDefault(), panel, market));
                waitsForOrderSync |= HourlyReconcilePolicy.WaitsOnlyForOrderSync(choice, panel, market, facts);
            }
            decisions[variantId] = HourlyReconcilePolicy.Decide(choice, panel, market, facts);
            if (decisions[variantId] == HourlyDecisions.WaitConfirmation) notes[variantId] = HourlyReconcilePolicy.WaitNote(panel, market, facts);
        }

        // K2: a raise held back only by an order sync that has not caught up yet waits for it (the notification grace from the
        // read's end, or the next order read), at most OrderSyncWait after the read; nothing of this round is kept but the
        // previous cycle's judgement (final either way). Then it decides again from scratch, order activity included.
        if (breaker is null && readsOrders && waitsForOrderSync && HourlyReconcilePolicy.OrderSyncRecheckAt(readEnd, now) is { } recheckAt)
            return await FullStockReconcileNightly.WaitAsync(db, run, correlationId, recheckAt, now, roundJobId, "FULL_STOCK_HOURLY_ORDER_SYNC_WAIT",
                "Saatlik kontrol: pazaryerinde stok panelden az; yükseltmeden önce okumadan sonraki sipariş okuması bekleniyor.", cancellationToken);

        var shadow = run.Mode == FullStockReconcileModes.Shadow;
        var sendIds = decisions.Where(x => x.Value == HourlyDecisions.Send).Select(x => x.Key).ToList();
        var isHepsiburada = string.Equals(connection.PlatformCode, "HEPSIBURADA", StringComparison.OrdinalIgnoreCase);
        // What DIFF sends (and SHADOW would send): the normal plan of the variants decided "send", with every composer exclusion.
        var plan = breaker is not null || sendIds.Count == 0 ? new FullStockReconcileRuns.Plan([], [], [], [])
            : await FullStockReconcileRuns.PlanAsync(db, tenantId, connection, cancellationToken, sendIds, fulfilledPrice: isHepsiburada);
        var sends = !shadow && breaker is null && plan.Units.Count > 0;
        var (held, heldReason) = sends ? await FullStockReconcileRuns.ScheduledHoldsAsync(db, tenantId, connection, plan, configuration, now, cancellationToken) : ([], null);
        var planned = plan.Lines.Select(line => line.VariantId).ToHashSet();

        if (breaker != HourlyBreakers.ListingsDrop)
            await WriteLinesAsync(db, run, selection, byVariant, decisions, notes, shadow, breaker is not null, planned, now, cancellationToken);
        run.ListingsRead = comparison.ListingsRead;
        run.SameCount = selection.Count(NightlyReadKinds.Same);
        run.DiffCount = different.Count;
        run.DiffStockCount = different.Count(choice => choice.StockDiff);
        run.DiffPriceCount = different.Count(choice => choice.PriceDiff);
        run.UnreadableNotSendableCount = selection.Count(NightlyReadKinds.UnreadableNotSendable);
        run.WouldSendCount = breaker is null ? plan.Lines.Count : sendIds.Count;
        var tally = FullStockReconcileNightly.Tally(run.OutcomeJson);
        foreach (var code in new[] { HourlyDecisions.WaitConfirmation, HourlyDecisions.InFlight, HourlyDecisions.Damped, HourlyDecisions.UnreadableHeld })
            tally[code] = decisions.Values.Count(decision => decision == code);
        run.OutcomeJson = JsonSerializer.Serialize(tally);
        if (breaker is not null) return await StopAsync(db, run, connection, breaker, breakerNote!, now, cancellationToken);
        // A trusted read ends the connection's run of failed cycles (K7's problem record closes on its own).
        await RecordHealthAsync(db, run, null, null, now, cancellationToken);
        if (sends)
        {
            FullStockReconcileNightly.SetPlan(run, plan, held, heldReason);
            FullStockReconcileNightly.SetPhase(run, FullStockReconcilePhases.Send, now);
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }
        FullStockReconcileNightly.SetPhase(run, FullStockReconcilePhases.Done, now);
        await db.SaveChangesAsync(cancellationToken);
        return await FullStockReconcileRuns.CompleteAsync(db, run, connection, now, cancellationToken);
    }

    private static async Task WriteLinesAsync(AppDbContext db, FullStockReconcileRun run, NightlyDiffSelection selection, IReadOnlyDictionary<Guid, NightlyReadRow> byVariant, IReadOnlyDictionary<Guid, string> decisions,
        IReadOnlyDictionary<Guid, string> notes, bool shadow, bool stopped, IReadOnlySet<Guid> planned, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var chosen = selection.Choices.Where(choice => !NotLines.Contains(choice.Kind)).ToList();
        if (chosen.Count == 0) return;
        var ids = chosen.Select(choice => choice.VariantId).ToArray();
        var offers = (await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == run.TenantId && x.ConnectionId == run.ConnectionId && ids.Contains(x.VariantId))
            .Select(x => new { x.VariantId, x.Id, x.PriceVersion, x.Status }).ToListAsync(cancellationToken))
            .GroupBy(x => x.VariantId).ToDictionary(group => group.Key, group => group.OrderBy(x => x.Status == "ACTIVE" ? 0 : 1).First());
        var versions = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == run.TenantId && x.LocationCode == "MAIN" && ids.Contains(x.VariantId))
            .ToDictionaryAsync(x => x.VariantId, x => x.ProjectionVersion, cancellationToken);
        foreach (var choice in chosen)
        {
            var variantId = choice.VariantId;
            byVariant.TryGetValue(variantId, out var row);
            NightlyReadCell? Cell(string field) => row?.Cells.FirstOrDefault(cell => cell.Field == field);
            offers.TryGetValue(variantId, out var offer);
            var decision = decisions.GetValueOrDefault(variantId, HourlyDecisions.NotSent);
            var (outcome, note) = choice.Kind switch
            {
                NightlyReadKinds.UnreadableNotSendable => (NightlyReconcileOutcomes.NotSendable, choice.Note),
                NightlyReadKinds.Skipped => (NightlyReconcileOutcomes.SkippedBySend, choice.Note),
                _ when decision == HourlyDecisions.Send => shadow ? (HourlyDecisions.WouldSend, choice.Note)
                    : stopped ? (HourlyDecisions.BreakerHeld, choice.Note)
                    : planned.Contains(variantId) ? ((string?)null, choice.Note)
                    : (NightlyReconcileOutcomes.NotSentExcluded, (string?)"Gönderim planına alınmadı (bağ, teklif ya da kod gönderilebilir değil)."),
                _ when decision == HourlyDecisions.NotSent => ((string?)null, choice.Note),
                _ when notes.TryGetValue(variantId, out var why) => (decision, choice.Note is { Length: > 0 } read ? $"{why} {read}" : why),
                _ => (decision, choice.Note)
            };
            db.FullStockReconcileLines.Add(new FullStockReconcileLine
            {
                Id = Guid.CreateVersion7(),
                TenantId = run.TenantId,
                RunId = run.Id,
                ConnectionId = run.ConnectionId,
                VariantId = variantId,
                OfferId = offer?.Id,
                DiffFields = choice.DiffFields,
                ReadOutcome = choice.Kind,
                PanelStockAtRead = Cell(MarketplaceComparisonFields.Stock)?.Panel,
                MarketStockAtRead = Cell(MarketplaceComparisonFields.Stock)?.Marketplace,
                PanelSaleAtRead = Cell(MarketplaceComparisonFields.SalePrice)?.Panel,
                MarketSaleAtRead = Cell(MarketplaceComparisonFields.SalePrice)?.Marketplace,
                PanelListAtRead = Cell(MarketplaceComparisonFields.ListPrice)?.Panel,
                MarketListAtRead = Cell(MarketplaceComparisonFields.ListPrice)?.Marketplace,
                ProjectionVersionAtRead = versions.TryGetValue(variantId, out var version) ? version : null,
                PriceVersionAtRead = offer?.PriceVersion,
                Outcome = outcome,
                OutcomeNote = note is { Length: > 500 } ? note[..500] : note,
                CreatedAt = now,
                UpdatedAt = now
            });
        }
    }

    // K9: the previous run whose read tripped no breaker (a stopped cycle sent nothing), when it is an hourly DIFF cycle that
    // sent, has its sent lines judged by this read (the nightly proof's rules, as its final read). Its streak of "not
    // reflected" feeds K5. Called only for a trusted read.
    private static async Task JudgePreviousAsync(AppDbContext db, FullStockReconcileRun run, PlatformConnection connection, MarketplaceComparisonRun proof, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var previous = await db.FullStockReconcileRuns
            .Where(x => x.TenantId == run.TenantId && x.ConnectionId == run.ConnectionId && x.Id != run.Id && x.CreatedAt <= run.CreatedAt && x.Breaker == null && x.Status != FullStockReconcilePolicy.Cancelled)
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).FirstOrDefaultAsync(cancellationToken);
        if (previous is not { Cycle: FullStockReconcileCycles.Hourly, Mode: FullStockReconcileModes.Diff, Status: FullStockReconcilePolicy.Completed or FullStockReconcilePolicy.Incomplete }) return;
        if (!await db.FullStockReconcileLines.AnyAsync(x => x.TenantId == run.TenantId && x.RunId == previous.Id && x.Outcome == null, cancellationToken)) return;
        await FullStockReconcileNightly.ClassifyAsync(db, previous, connection, proof, final: true, now, cancellationToken);
    }

    // The race between the read and the send (K2), on the batch as built now, for every line whatever its difference: a line
    // whose stock would go out above the marketplace stock the read saw (or unknown there) on a variant that had an order, a
    // cancellation or a return since the read began (within the margin) is withheld from the batch; its line waits for
    // confirmation again (the price of such a line waits with it: the composer has no stock-only hold per line). Returns the
    // variants withheld.
    internal static async Task<HashSet<Guid>> WithholdAtSendAsync(AppDbContext db, FullStockReconcileRun run, IReadOnlyList<PriceInventoryPushLine> built, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (run.Cycle != FullStockReconcileCycles.Hourly || built.Count == 0) return [];
        var outgoing = built.Where(line => !line.QuantityOmitted).GroupBy(line => line.VariantId).ToDictionary(group => group.Key, group => group.Max(line => line.Quantity));
        var ids = outgoing.Keys.ToArray();
        var lines = await db.FullStockReconcileLines.Where(x => x.TenantId == run.TenantId && x.RunId == run.Id && ids.Contains(x.VariantId) && x.Outcome == null).ToListAsync(cancellationToken);
        var raising = lines.Where(line => line.MarketStockAtRead is not { } market || outgoing[line.VariantId] > market).ToList();
        if (raising.Count == 0) return [];
        var readStart = run.ReadComparisonRunId is { } readId
            ? await db.MarketplaceComparisonRuns.AsNoTracking().Where(x => x.TenantId == run.TenantId && x.Id == readId).Select(x => x.StartedAt ?? x.CreatedAt).SingleOrDefaultAsync(cancellationToken)
            : run.CreatedAt;
        var activity = await ActivityAsync(db, run.TenantId, run.ConnectionId, raising.Select(line => line.VariantId).ToArray(), readStart - MarketplaceComparisonPolicy.OrderActivityMargin, cancellationToken);
        var withheld = new HashSet<Guid>();
        foreach (var line in raising.Where(line => activity.Contains(line.VariantId)))
        {
            line.Outcome = HourlyDecisions.WaitConfirmation;
            line.OutcomeNote = "Okumadan sonra bu bedende sipariş, iptal ya da iade geldi; stok yükseltilmedi, bir sonraki turda yeniden bakılır.";
            line.UpdatedAt = now;
            withheld.Add(line.VariantId);
        }
        if (withheld.Count == 0) return withheld;
        var tally = FullStockReconcileNightly.Tally(run.OutcomeJson);
        tally[HourlyDecisions.WaitConfirmation] = tally.GetValueOrDefault(HourlyDecisions.WaitConfirmation) + withheld.Count;
        run.OutcomeJson = JsonSerializer.Serialize(tally);
        return withheld;
    }

    // The connection's active offers on a non-draft card (the read's difference set is chosen from them).
    private static async Task<List<Guid>> CandidatesAsync(AppDbContext db, Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        await (from offer in db.ChannelOffers.AsNoTracking()
               join variant in db.ProductVariants.AsNoTracking() on new { offer.TenantId, offer.VariantId } equals new { variant.TenantId, VariantId = variant.Id }
               join product in db.Products.AsNoTracking() on new { variant.TenantId, variant.ProductId } equals new { product.TenantId, ProductId = product.Id }
               where offer.TenantId == tenantId && offer.ConnectionId == connectionId && offer.Status == "ACTIVE" && product.Status != ProductStatus.Draft
               select offer.VariantId).Distinct().ToListAsync(cancellationToken);

    // Variants with an order, a cancellation or a return on this connection since the given time.
    internal static async Task<HashSet<Guid>> ActivityAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid[] variantIds, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var start = since.ToUniversalTime();
        var orders = await (from orderLine in db.OrderLines.AsNoTracking()
                            join order in db.Orders.AsNoTracking() on new { orderLine.TenantId, Id = orderLine.OrderId } equals new { order.TenantId, order.Id }
                            where orderLine.TenantId == tenantId && order.ConnectionId == connectionId && orderLine.VariantId != null && variantIds.Contains(orderLine.VariantId.Value)
                                && (order.OrderedAt >= start || orderLine.CancelledAt >= start || orderLine.CancelSeenAt >= start)
                            select orderLine.VariantId!.Value).Distinct().ToListAsync(cancellationToken);
        var returns = await (from returnLine in db.ReturnLines.AsNoTracking()
                             join claim in db.ReturnClaims.AsNoTracking() on new { returnLine.TenantId, Id = returnLine.ClaimId } equals new { claim.TenantId, claim.Id }
                             join orderLine in db.OrderLines.AsNoTracking() on new { returnLine.TenantId, Id = returnLine.OrderLineId } equals new { orderLine.TenantId, orderLine.Id }
                             where returnLine.TenantId == tenantId && claim.ConnectionId == connectionId && orderLine.VariantId != null && variantIds.Contains(orderLine.VariantId.Value)
                                 && (claim.CreatedAt >= start || claim.DecidedAt >= start || claim.LastRemoteModifiedAt >= start)
                             select orderLine.VariantId!.Value).Distinct().ToListAsync(cancellationToken);
        return [.. orders, .. returns];
    }

    // K2's "order sync fresh" (HourlyReconcilePolicy.OrderSyncFresh) for the connection, as the automatic send's order gate reads it.
    // ReadsOrders: the connection reads orders at all (a cycle waits for nothing else). The notification grace runs from the
    // read's end.
    private static async Task<(bool ReadsOrders, bool Fresh)> OrderSyncFreshAsync(AppDbContext db, Guid tenantId, Guid connectionId, DateTimeOffset readStart, DateTimeOffset readEnd, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var readsOrders = await db.ConnectionSyncPolicies.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "ORDERS" && x.Enabled, cancellationToken);
        if (!readsOrders) return (false, false);
        var cursor = await db.SyncCursors.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == OrderFreshnessGatePolicy.OrderReadCursor)
            .Select(x => new { x.LastAttemptAt, x.LastSuccessAt }).SingleOrDefaultAsync(cancellationToken);
        if (cursor is null) return (true, false);
        if (OrderFreshnessGatePolicy.OrdersReadAfter(readStart, cursor.LastAttemptAt, cursor.LastSuccessAt)) return (true, true);
        if (!OrderFreshnessGatePolicy.NotificationGraceElapsed(readEnd, now) || !await ScheduledJobProducer.WebhookHealthyAsync(db, tenantId, connectionId, now, cancellationToken)) return (true, false);
        var notificationsPending = await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId
            && (x.JobType == MarketplaceJobTypes.WebhookIngest || x.JobType == MarketplaceJobTypes.ShopifyWebhookIngest || x.JobType == MarketplaceJobTypes.HepsiburadaWebhookIngest)
            && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled), cancellationToken);
        return (true, HourlyReconcilePolicy.OrderSyncFresh(true, readStart, readEnd, cursor.LastAttemptAt, cursor.LastSuccessAt, now, webhookHealthy: true, notificationsPending));
    }
}
