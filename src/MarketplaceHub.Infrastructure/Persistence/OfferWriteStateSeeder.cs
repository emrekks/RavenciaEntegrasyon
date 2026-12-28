using System.Diagnostics;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// Gives the offer write model's shadow its log once the host has one, and writes its counters in one line every five
// minutes when any moved (nothing when all stayed at zero growth). COD-011 (audit of 6 Dec 2026): F1's switch criteria
// count these lines too (failed, cancelled, dropped and cut at shutdown must be 0 over the window, or explained), so a
// worker stopping (every deploy) first gives its background folds a few seconds, then writes the last partial window with
// how many folds it had to cut, instead of losing both without a trace.
internal sealed class OfferWriteShadowStartup(OfferWriteModel shadow, ILogger<OfferWriteShadowStartup> logger, TimeProvider timeProvider) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan ShutdownDrain = TimeSpan.FromSeconds(5);
    private (long Failures, long Conflicts, long Retried, long Cancelled, long Dropped, long Cut) last;
    private (long Mirrored, long Left, long Skipped, long Failures, long OverBudget) lastMirror;
    private (long Model, long FellBack, long NoCode, long ReadFailures, long Accepted) lastDecisions;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        shadow.WarnAboutAcceptSwitches(PlatformProfile.All.Select(profile => profile.Code));
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await shadow.DrainAtShutdownAsync(ShutdownDrain);
        Summarize(shadow, "at shutdown", always: true);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(Every, timeProvider, stoppingToken);
                Summarize(shadow, "last 5 minutes", always: false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private void Summarize(OfferWriteModel shadow, string window, bool always)
    {
        var now = (shadow.Failures, shadow.Conflicts, shadow.Retried, shadow.Cancelled, shadow.Dropped, shadow.CutAtShutdown);
        if (always || now != last)
            logger.LogInformation("Offer write shadow, {Window}: {Failures} failed, {Conflicts} rows left after a retry, {Retried} rows retried, {Cancelled} cancelled, {Dropped} dropped, {Cut} cut at shutdown (enabled: {Enabled})",
                window, now.Failures - last.Failures, now.Conflicts - last.Conflicts, now.Retried - last.Retried, now.Cancelled - last.Cancelled, now.Dropped - last.Dropped, now.CutAtShutdown - last.Cut, shadow.Enabled);
        last = now;
        // The in-transaction write (the model's write path of a polled answer): failures and over-budget saves leave their rows to
        // the background fold, so they are counted, never lost.
        var mirror = (shadow.Mirrored, shadow.MirrorLeft, shadow.MirrorSkipped, shadow.MirrorFailures, shadow.MirrorOverBudget);
        if (always || mirror != lastMirror)
            logger.LogInformation(
                "Offer write shadow mirror, {Window}: {Folded} send log rows folded in the pipeline's transaction, {Left} left for the background fold, "
                + "{Skipped} saves without a usable transaction, {Failed} failed, {OverBudget} over their time budget (enabled: {Enabled})",
                window, mirror.Mirrored - lastMirror.Mirrored, mirror.MirrorLeft - lastMirror.Left, mirror.MirrorSkipped - lastMirror.Skipped,
                mirror.MirrorFailures - lastMirror.Failures, mirror.MirrorOverBudget - lastMirror.OverBudget, shadow.MirrorEnabled);
        lastMirror = mirror;
        // F2 (OfferWriteDecision): offers whose automatic send decision was the model's, fell back to legacy, met the no-code rule.
        var decisions = (shadow.DecidedByModel, shadow.DecisionFellBack, shadow.DecisionNoCode, shadow.DecisionReadFailures, shadow.DecisionAccepted);
        if (decisions != lastDecisions)
            logger.LogInformation("Offer write model decisions, {Window}: {Model} decided by the model, {FellBack} fell back to legacy, {NoCode} without a code, {ReadFailures} model reads failed, {Accepted} left out by an accepted reason",
                window, decisions.DecidedByModel - lastDecisions.Model, decisions.DecisionFellBack - lastDecisions.FellBack, decisions.DecisionNoCode - lastDecisions.NoCode, decisions.DecisionReadFailures - lastDecisions.ReadFailures,
                decisions.DecisionAccepted - lastDecisions.Accepted);
        lastDecisions = decisions;
    }
}

// Seeds inventory.offer_write_states for the ACTIVE offers that have no row yet (offer write model, plan of 5 Dec 2026,
// phase F0), once per worker start, as ProductMediaRenditionBackfill gives old photos their thumbnails: it starts after the
// worker is up, walks each connection's offers by id in small batches with a pause between them, and skips every offer
// that already has a row, so a stopped pass simply resumes at the next start and a second pass writes nothing.
// - Desired values: OfferDesiredValues (the composer's own source), version 1.
// - Confirmed values: the offer's LastSent* as LEGACY; marks current with nothing confirmed is decision B's baseline
//   (SuppressedThrough = the desired version: it goes only after the next change).
// - A send in flight (a PRICE_INVENTORY_SYNC job in its POLL phase) is the lane's in-flight value.
// Each batch is its own short transaction of INSERT … ON CONFLICT DO NOTHING (a row the live shadow made meanwhile stays):
// no lock on channel_offers beyond the foreign key's share lock of the batch's rows. Off with the shadow's switch.
public sealed class OfferWriteStateSeeder(IServiceScopeFactory scopes, TimeProvider timeProvider, ILogger<OfferWriteStateSeeder> logger) : BackgroundService
{
    private static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(2);
    // A short breath between batches keeps the pass a background load on the shared host.
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(200);
    public const int BatchSize = 200;

    public sealed record Outcome(int Connections, int Seeded, int InFlight, int FailedBatches = 0);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!ModelEnabled()) return;
        try
        {
            await Task.Delay(StartDelay, timeProvider, stoppingToken);
            var watch = Stopwatch.StartNew();
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Outcome? outcome = null;
            // Second worker (A1): one copy seeds; another that starts meanwhile leaves the pass to it.
            if (!await SingleCopyWork.TryRunAsync(db, SingleCopyWork.OfferWriteSeed, async token => outcome = await RunAsync(db, Pause, timeProvider, token, logger: logger), stoppingToken))
            {
                logger.LogInformation("Offer write state seeding skipped: another worker copy is running it");
                return;
            }
            if (outcome is null) return;
            logger.LogInformation("Offer write state seeding finished: {Connections} connections, {Seeded} offers seeded, {InFlight} sends in flight, {Failed} batches failed, in {ElapsedSeconds:0.0} s",
                outcome.Connections, outcome.Seeded, outcome.InFlight, outcome.FailedBatches, watch.Elapsed.TotalSeconds);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception exception) { logger.LogWarning(exception, "Offer write state seeding stopped; the next worker start resumes it"); }
    }

    // The container's offer write model (its switch read as it is now).
    private bool ModelEnabled()
    {
        using var scope = scopes.CreateScope();
        return OfferWriteModel.From(scope.ServiceProvider).Enabled;
    }

    // onlyTenantId: one tenant's connections (a test); null: every tenant.
    internal static async Task<Outcome> RunAsync(AppDbContext db, TimeSpan pause, TimeProvider timeProvider, CancellationToken cancellationToken, int batchSize = BatchSize, Guid? onlyTenantId = null, ILogger? logger = null)
    {
        var shadow = OfferWriteModel.Of(db);
        if (!shadow.Enabled) return new(0, 0, 0);
        var connections = await db.PlatformConnections.AcrossTenants("PlatformConnection@OfferWriteStateSeeder.RunAsync").AsNoTracking()
            .Where(x => x.Status != ConnectionLeftovers.DeletedStatus && (onlyTenantId == null || x.TenantId == onlyTenantId))
            .OrderBy(x => x.Id)
            .Select(x => new { x.Id, x.TenantId, x.PlatformCode })
            .ToListAsync(cancellationToken);
        int seeded = 0, inFlight = 0, failed = 0;
        // A batch (or a connection) that fails (a foreign key, a timeout) is counted and logged; the pass goes on with the next.
        bool Failed(Exception exception, Guid connectionId)
        {
            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested) return false;
            failed++;
            logger?.LogWarning(exception, "Offer write state seeding: a batch of connection {ConnectionId} failed; the pass goes on", connectionId);
            return true;
        }
        foreach (var connection in connections)
        {
            using var part = db.ServeTenant(connection.TenantId);
            var platformCode = connection.PlatformCode.Trim().ToUpperInvariant();
            Dictionary<Guid, (Guid JobId, PriceInventoryPushLine Line, DateTimeOffset SubmittedAt)> sending;
            try { sending = await InFlightLinesAsync(db, connection.TenantId, connection.Id, cancellationToken); }
            catch (Exception exception) when (Failed(exception, connection.Id)) { continue; }
            var cursor = Guid.Empty;
            while (true)
            {
                // The next offers without a row, by id (PostgreSQL's uuid order, kept by the cursor).
                List<Guid> ids;
                try
                {
                    ids = await db.Database.SqlQuery<Guid>($"""
                        SELECT o."Id" AS "Value" FROM inventory.channel_offers o
                        WHERE o."TenantId" = {connection.TenantId} AND o."ConnectionId" = {connection.Id} AND o."Status" = 'ACTIVE' AND o."Id" > {cursor}
                          AND NOT EXISTS (SELECT 1 FROM inventory.offer_write_states s WHERE s."OfferId" = o."Id")
                        ORDER BY o."Id" LIMIT {batchSize}
                        """).ToListAsync(cancellationToken);
                }
                catch (Exception exception) when ((DatabaseFaults.IsStoreFault(exception) || exception is OperationCanceledException) && Failed(exception, connection.Id)) { break; }
                if (ids.Count == 0) break;
                cursor = ids[^1];
                try
                {
                    await SeedBatchAsync(ids);
                }
                catch (Exception exception) when (Failed(exception, connection.Id)) { }
                if (ids.Count < batchSize) break;
                if (pause > TimeSpan.Zero) await Task.Delay(pause, timeProvider, cancellationToken);
            }

            async Task SeedBatchAsync(List<Guid> ids)
            {
                var batch = await (from offer in db.ChannelOffers.AsNoTracking()
                                   join variant in db.ProductVariants.AsNoTracking() on new { offer.TenantId, offer.VariantId } equals new { variant.TenantId, VariantId = variant.Id }
                                   join inventory in db.InventoryItems.AsNoTracking().Where(x => x.LocationCode == "MAIN") on new { offer.TenantId, offer.VariantId } equals new { inventory.TenantId, inventory.VariantId } into inventories
                                   from inventory in inventories.DefaultIfEmpty()
                                   join link in db.MarketplaceVariantLinks.AsNoTracking() on new { offer.TenantId, offer.ConnectionId, offer.VariantId } equals new { link.TenantId, link.ConnectionId, link.VariantId } into links
                                   from link in links.DefaultIfEmpty()
                                   where offer.TenantId == connection.TenantId && ids.Contains(offer.Id)
                                   select new { Offer = offer, Variant = variant, Inventory = inventory, Depot = link == null ? null : link.FulfilledByMarketplace })
                    .ToListAsync(cancellationToken);
                var cards = await PriceInventoryComposer.CardPanelPricesAsync(db, connection.TenantId, batch.Select(row => row.Variant.ProductId), cancellationToken);
                var now = timeProvider.GetUtcNow();
                var rows = new List<OfferWriteState>();
                foreach (var row in batch)
                {
                    var inventory = row.Inventory ?? new InventoryItem { TenantId = row.Offer.TenantId, VariantId = row.Offer.VariantId, LocationCode = "MAIN" };
                    var desired = OfferDesiredValues.For(platformCode, row.Offer, row.Variant, cards, inventory, row.Depot);
                    if (row.Inventory is null && desired.StockMode == OfferLaneModes.Send) desired = desired with { StockMode = OfferLaneModes.NoInventory };
                    var state = OfferWriteModel.NewRow(connection.TenantId, connection.Id, platformCode, row.Offer.Id, row.Offer.VariantId, now);
                    state.StockSourceStamp = desired.StockStamp.Length > 200 ? desired.StockStamp[..200] : desired.StockStamp;
                    state.PriceSourceStamp = desired.PriceStamp.Length > 300 ? desired.PriceStamp[..300] : desired.PriceStamp;
                    var stockMarkCurrent = row.Inventory is not null && row.Offer.LastStockProjectionVersion == row.Inventory.ProjectionVersion;
                    var priceMarkCurrent = row.Offer.LastPriceHash == PriceInventoryComposer.CurrentPriceHash(platformCode, row.Offer);
                    OfferWriteModel.SeedLegacy(state, desired, stockMarkCurrent, priceMarkCurrent, row.Offer.LastSentCode,
                        row.Offer.LastSentQuantity, row.Offer.LastSentSalePrice, row.Offer.LastSentListPrice, row.Offer.LastSentAt);
                    if (sending.TryGetValue(row.Offer.Id, out var flight))
                    {
                        OfferWriteModel.SeedInFlight(state, flight.JobId, flight.Line, flight.SubmittedAt);
                        inFlight++;
                    }
                    rows.Add(state);
                }
                seeded += await shadow.SeedAsync(db, rows, cancellationToken);
            }
        }
        return new(connections.Count, seeded, inFlight, failed);
    }

    // The lines of the connection's price/stock jobs that went and wait for their result (POLL phase).
    private static async Task<Dictionary<Guid, (Guid JobId, PriceInventoryPushLine Line, DateTimeOffset SubmittedAt)>> InFlightLinesAsync(AppDbContext db, Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var jobs = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.PriceInventorySync
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled))
            .OrderBy(x => x.CreatedAt)
            .Select(x => new { x.Id, x.PayloadJson })
            .ToListAsync(cancellationToken);
        var lines = new Dictionary<Guid, (Guid, PriceInventoryPushLine, DateTimeOffset)>();
        foreach (var job in jobs)
        {
            PriceInventoryJobPayload? payload;
            try { payload = JsonSerializer.Deserialize<PriceInventoryJobPayload>(job.PayloadJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }); }
            catch (JsonException) { continue; }
            if (payload is null || !string.Equals(payload.Phase, "POLL", StringComparison.OrdinalIgnoreCase) || payload.SubmittedAt is not { } submittedAt) continue;
            foreach (var line in payload.Lines) lines[line.OfferId] = (job.Id, line, submittedAt);
        }
        return lines;
    }
}
