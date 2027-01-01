using System.Data;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// POST /variants/bulk-writes (VariantBulkWriteCommand): many variants' panel prices, stock counts and offer prices in one
// request. Until 19 Dec 2026 the window sent each write as its own request, then (15 Dec) 50 cells a request with each
// write still its own scope, reads and save: 511 panel prices over six following marketplaces were 3.086 saves, 70 s on
// live. Here the rows are written in chunks, each chunk read with a few queries and saved once:
// - Stock first (the window's order), StockChunkRows rows a SERIALIZABLE transaction, run again on a collision as the single
//   write is (SerializableWriteRetry); each row is the single write's compare-and-set against the on-hand the screen read.
// - Then panel prices and offers, PriceChunkRows rows a save, in the order sent: each write is checked against the rows as
//   the earlier writes of the request left them (a second write of the same variant or offer at the version first loaded
//   is refused as changed meanwhile, as one request after the other was).
// Every write keeps its single request's rules and answers (VariantDefaultPriceWrite, ChannelOfferEdits, ManualStockSets),
// its change-log and audit rows and its queued marketplace sends with the
// same dedup keys (StockProjectionOutbox: the automatic price / stock gates and the offer model's rules are the dispatch's,
// unchanged). Partial outcome: a refused write leaves the others saved, as before; a refused panel price skips its row's
// offers. A chunk whose save fails as a whole (a row changed by someone else between its read and the save) is read and
// written again; when it keeps failing, or fails otherwise, each of its writes runs as its single request in a scope of its
// own (the old path), so a failure never answers for more writes than it touched.
internal sealed class VariantBulkWriteService(IServiceScopeFactory scopes, TimeProvider timeProvider, ILogger<VariantBulkWriteService> logger) : IVariantBulkWriteService
{
    // A request's limits, the window's own (variant-bulk-write.ts): the answer the Idempotency-Key keeps for a resend is at most
    // 1 MiB (IdempotentResponse.MaximumStoredBodyBytes), and a refused write answers with its message, about 210 bytes (a saved
    // one about 100). 3.500 writes with every offer refused answer about 0.7 MiB (VariantBulkWritePostgreSqlTests); 2.000 rows
    // and 14.000 writes answered 2.8 MB, which would replay as an empty 200 and the window would call saved writes failed.
    internal const int MaxRows = 1000;
    internal const int MaxWrites = 3500;
    internal const int PriceChunkRows = 100;
    internal const int StockChunkRows = 200;
    private const int PriceChunkAttempts = 3;

    // A test's hook: runs after a price chunk read its rows and changed them, before it saves them (another writer moving a row meanwhile).
    internal Func<CancellationToken, Task>? BeforePriceSave { get; init; }
    // A test's hook: runs in a stock chunk's transaction after it read its rows and changed them, before it saves them.
    internal Func<CancellationToken, Task>? BeforeStockSave { get; init; }

    private sealed record Answers(VariantBulkWriteResult?[] Panel, VariantBulkWriteResult?[] Stock, List<VariantBulkWriteResult>[] Offers);
    private sealed record StockRow(int Index, Guid VariantId, StockSetCommand Command, string Key);

    public async Task<ServiceResult<VariantBulkWriteView>> WriteAsync(Guid tenantId, Guid userId, VariantBulkWriteCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        var rows = command.Rows ?? [];
        if (rows.Count == 0) return Refused("VALIDATION_FAILED", "Kaydedilecek değişiklik yok.", 422);
        // The whole body is checked before any write runs: a missing row, offer, id or command refuses the request, so it
        // never stops half-way after earlier writes were saved.
        if (rows.Any(row => row is null || row.VariantId == Guid.Empty || (row.Offers ?? []).Any(offer => offer is null || offer.OfferId == Guid.Empty || offer.Command is null)))
            return Refused("INVALID_REQUEST_BODY", "Değişikliklerden biri eksik ya da okunamadı; sayfayı yenileyip yeniden deneyin.", 400);
        var writes = rows.Sum(row => (row.PanelPrice is null ? 0 : 1) + (row.Stock is null ? 0 : 1) + (row.Offers?.Count ?? 0));
        if (rows.Count > MaxRows || writes > MaxWrites)
            return Refused("VALIDATION_FAILED", $"Tek seferde en fazla {MaxRows} varyant satırı ve {MaxWrites} değişiklik kaydedilebilir.", 422);
        if (rows.Any(row => row.PanelPrice is null && row.Stock is null && (row.Offers?.Count ?? 0) == 0))
            return Refused("VALIDATION_FAILED", "Boş varyant satırı gönderildi.", 422);
        var clock = Stopwatch.StartNew();
        var answers = new Answers(new VariantBulkWriteResult?[rows.Count], new VariantBulkWriteResult?[rows.Count], [.. rows.Select(_ => new List<VariantBulkWriteResult>())]);
        var stockRows = rows.Select((row, index) => (row, index)).Where(x => x.row.Stock is not null)
            .Select(x => new StockRow(x.index, x.row.VariantId,
                new StockSetCommand(x.row.Stock!.OnHand, x.row.Stock.ExpectedOnHand, command.Reason ?? "", StockKey(userId, idempotencyKey, x.index), x.row.Stock.Relative), StockKey(userId, idempotencyKey, x.index)))
            .ToList();
        foreach (var refused in stockRows.Where(row => ManualStockSets.Refusal(row.Command) is not null).ToList())
        {
            answers.Stock[refused.Index] = VariantBulkWriteResult.Of(refused.VariantId, ManualStockSets.Refusal(refused.Command)!.Error!);
            stockRows.Remove(refused);
        }
        foreach (var chunk in stockRows.Chunk(StockChunkRows))
            await WriteStockChunkAsync(tenantId, userId, chunk, correlationId, answers, cancellationToken);
        var priceRows = rows.Select((row, index) => (row, index)).Where(x => x.row.PanelPrice is not null || (x.row.Offers?.Count ?? 0) > 0).ToList();
        foreach (var chunk in priceRows.Chunk(PriceChunkRows))
            await WritePriceChunkAsync(tenantId, userId, chunk, command.Reason, correlationId, answers, cancellationToken);
        logger.LogInformation("Variant bulk write: {Rows} rows, {Writes} writes, {Failed} refused in {ElapsedMs} ms", rows.Count, writes,
            answers.Panel.Concat(answers.Stock).Concat(answers.Offers.SelectMany(x => x)).Count(answer => answer is { Status: not 200 }), clock.ElapsedMilliseconds);
        return ServiceResult<VariantBulkWriteView>.Ok(new([.. rows.Select((row, index) => new VariantBulkRowResult(row.VariantId, answers.Panel[index], answers.Stock[index], answers.Offers[index]))]));
    }

    private static ServiceResult<VariantBulkWriteView> Refused(string code, string message, int status) => ServiceResult<VariantBulkWriteView>.Fail(code, message, status);

    // A stock row's ledger key (and source event): the request's key, its user and the row's place, so the same request sent
    // again under its key finds the movements it made (InventoryService.ReplayAsync's rule) instead of writing them twice.
    private static string StockKey(Guid userId, string idempotencyKey, int index) =>
        $"variant-bulk:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{userId:N}:{idempotencyKey}")))[..32]}:{index}";

    // ---- Stock ------------------------------------------------------------------------------------------------------------

    private async Task WriteStockChunkAsync(Guid tenantId, Guid userId, IReadOnlyList<StockRow> chunk, string correlationId, Answers answers, CancellationToken cancellationToken)
    {
        Dictionary<int, VariantBulkWriteResult>? written;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            written = await SerializableWriteRetry.RunAsync(db, token => SetStockOnceAsync(db, tenantId, userId, chunk, correlationId, token), () => null, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Variant bulk write: a stock chunk of {Rows} rows failed; its rows run one by one", chunk.Count);
            written = null;
        }
        if (written is null)
        {
            foreach (var row in chunk)
                answers.Stock[row.Index] = await RunSingleAsync(row.VariantId, async services =>
                {
                    var result = await services.GetRequiredService<IInventoryService>().SetOnHandAsync(tenantId, userId, row.VariantId, row.Command, row.Key, correlationId, cancellationToken);
                    return (result.Error, result.Value?.Version);
                }, cancellationToken);
            return;
        }
        foreach (var (index, answer) in written) answers.Stock[index] = answer;
    }

    // One attempt of a stock chunk, as InventoryService.SetOnHandOnceAsync is for one row: in one SERIALIZABLE transaction the
    // rows' MAIN items are read, each row compares and sets in order, the shortfall notices close and the dispatches queue.
    private async Task<Dictionary<int, VariantBulkWriteResult>?> SetStockOnceAsync(AppDbContext db, Guid tenantId, Guid userId, IReadOnlyList<StockRow> chunk, string correlationId, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var keys = chunk.Select(row => row.Key).ToArray();
        var replays = await db.StockLedgerEntries.AsNoTracking().Where(x => x.TenantId == tenantId && keys.Contains(x.IdempotencyKey)).ToDictionaryAsync(x => x.IdempotencyKey, StringComparer.Ordinal, cancellationToken);
        var variantIds = chunk.Select(row => row.VariantId).Distinct().ToArray();
        var items = await db.InventoryItems.Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId) && x.LocationCode == "MAIN").ToListAsync(cancellationToken);
        var byVariant = items.ToDictionary(x => x.VariantId);
        var opened = await MissingMainStock.OpenAsync(db, tenantId, [.. variantIds.Where(id => !byVariant.ContainsKey(id))], cancellationToken);
        foreach (var (variantId, item) in opened) byVariant[variantId] = item;
        // The reserved units are read for the items a row may change (the single write reads them only then).
        var changing = chunk.Where(row => !replays.ContainsKey(row.Key) && byVariant.TryGetValue(row.VariantId, out var item) && item.OnHand != Round(row.Command.OnHand))
            .Select(row => byVariant[row.VariantId].Id).Distinct().ToArray();
        var reserved = changing.Length == 0 ? [] : await db.StockReservations.Where(x => x.TenantId == tenantId && changing.Contains(x.InventoryItemId) && x.Status == ReservationStatus.Active)
            .GroupBy(x => x.InventoryItemId).Select(g => new { g.Key, Quantity = g.Sum(x => x.Quantity) }).ToDictionaryAsync(x => x.Key, x => x.Quantity, cancellationToken);
        var now = timeProvider.GetUtcNow();
        var written = new Dictionary<int, VariantBulkWriteResult>();
        var changes = new List<StockProjectionChange>();
        var changedItems = new HashSet<Guid>();
        foreach (var row in chunk)
        {
            if (replays.TryGetValue(row.Key, out var replay))
            {
                // The row's own earlier write answers it; a key that wrote another variant or count is refused (ManualStockSets.SameRequest).
                var prior = byVariant.GetValueOrDefault(row.VariantId);
                written[row.Index] = prior is not null && ManualStockSets.SameRequest(replay, prior.Id, userId, ManualStockSets.ChangeOf(row.Command), row.Command.Reason, row.Command.SourceEventId)
                    ? VariantBulkWriteResult.Ok(row.VariantId, prior.Version)
                    : VariantBulkWriteResult.Of(row.VariantId, ManualStockSets.KeyReused().Error!);
                continue;
            }
            if (!byVariant.TryGetValue(row.VariantId, out var item)) { written[row.Index] = NotFound(row.VariantId); continue; }
            var target = Round(row.Command.OnHand);
            if (ManualStockSets.AlreadyThere(row.Command, item.OnHand)) { written[row.Index] = VariantBulkWriteResult.Ok(row.VariantId, item.Version); continue; }
            if (item.OnHand != Round(row.Command.ExpectedOnHand)) { written[row.Index] = VariantBulkWriteResult.Of(row.VariantId, ManualStockSets.Changed(item.OnHand).Error!); continue; }
            if (reserved.TryGetValue(item.Id, out var units)) item.Reserved = units;
            else if (changing.Contains(item.Id)) item.Reserved = 0;
            var source = InventoryService.ManualSource(userId, row.Command.Reason, row.Command.SourceEventId, row.Key, correlationId, now);
            changes.Add(StockMovementWriter.SetOnHand(db, item, target, source, $"manual:{row.Command.SourceEventId.Trim()}"));
            changedItems.Add(item.Id);
            written[row.Index] = VariantBulkWriteResult.Ok(row.VariantId, item.Version);
        }
        // A row opened for a stock that was then refused is not kept (MissingMainStock).
        var kept = opened.Where(pair => chunk.Any(row => row.VariantId == pair.Key && written[row.Index].Status == 200)).ToList();
        foreach (var refused in opened.Except(kept)) db.Entry(refused.Value).State = EntityState.Detached;
        // Saved first: closing the shortfall notices looks the model up through the saved stock rows.
        if (kept.Count > 0) await db.SaveChangesAsync(cancellationToken);
        if (changes.Count > 0)
        {
            await StockMovementWriter.CloseShortfallNoticesAsync(db, tenantId, changedItems, now, cancellationToken);
            await StockProjectionOutbox.EnqueueAsync(db, tenantId, changes, now, cancellationToken);
            if (BeforeStockSave is { } beforeSave) await beforeSave(cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return written;
    }

    private static decimal Round(decimal value) => decimal.Round(value, 4, MidpointRounding.ToEven);

    // ---- Panel prices and offers ------------------------------------------------------------------------------------------

    private sealed record PriceChunkAnswers(Dictionary<int, VariantBulkWriteResult> Panel, Dictionary<int, List<VariantBulkWriteResult>> Offers);

    private async Task WritePriceChunkAsync(Guid tenantId, Guid userId, IReadOnlyList<(VariantBulkWriteRow Row, int Index)> chunk, string? reason, string correlationId, Answers answers, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var written = await WritePricesOnceAsync(db, tenantId, userId, chunk, reason, correlationId, cancellationToken);
                foreach (var (index, answer) in written.Panel) answers.Panel[index] = answer;
                foreach (var (index, offers) in written.Offers) answers.Offers[index].AddRange(offers);
                return;
            }
            catch (Exception exception) when (SerializableWriteRetry.IsRetryable(exception) && attempt < PriceChunkAttempts)
            {
                // A row changed by someone else between this chunk's read and its save: read again, the changed one is then refused.
                await Task.Delay(TimeSpan.FromMilliseconds(25 * attempt), cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Variant bulk write: a price chunk of {Rows} rows failed; its writes run one by one", chunk.Count);
                await WritePricesOneByOneAsync(tenantId, userId, chunk, reason, correlationId, answers, cancellationToken);
                return;
            }
        }
    }

    private async Task<PriceChunkAnswers> WritePricesOnceAsync(AppDbContext db, Guid tenantId, Guid userId, IReadOnlyList<(VariantBulkWriteRow Row, int Index)> chunk, string? reason, string correlationId, CancellationToken cancellationToken)
    {
        var variantIds = chunk.Where(x => x.Row.PanelPrice is not null).Select(x => x.Row.VariantId).Distinct().ToArray();
        var variants = variantIds.Length == 0 ? [] : await db.ProductVariants.Where(x => x.TenantId == tenantId && variantIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        var productIds = variants.Values.Select(x => x.ProductId).Distinct().ToArray();
        var products = productIds.Length == 0 ? [] : await db.Products.Where(x => x.TenantId == tenantId && productIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        var variantCounts = productIds.Length == 0 ? [] : await db.ProductVariants.Where(x => x.TenantId == tenantId && productIds.Contains(x.ProductId))
            .GroupBy(x => x.ProductId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken);
        var offerIds = chunk.SelectMany(x => x.Row.Offers ?? []).Select(x => x.OfferId).Distinct().ToArray();
        var offers = offerIds.Length == 0 ? [] : await db.ChannelOffers.Where(x => x.TenantId == tenantId && offerIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        var now = timeProvider.GetUtcNow();
        var written = new PriceChunkAnswers([], []);
        var queued = new List<OfferQueuedChange>();
        foreach (var (row, index) in chunk)
        {
            if (row.PanelPrice is { } price)
            {
                var panel = WritePanelPrice(db, tenantId, userId, row.VariantId, price, reason, correlationId, now, variants, products, variantCounts);
                written.Panel[index] = panel;
                if (panel.Status != 200) continue;
            }
            var answered = written.Offers[index] = [];
            foreach (var write in row.Offers ?? [])
            {
                if (VersionRefusal(write.OfferId, write.ExpectedVersion) is { } refusal) { answered.Add(refusal); continue; }
                // An offer of another variant (or tenant) is not this row's: not found, as the single write answers another tenant's.
                if (!offers.TryGetValue(write.OfferId, out var offer) || offer.VariantId != row.VariantId) { answered.Add(NotFound(write.OfferId)); continue; }
                if (ChannelOfferEdits.Refusal(offer, write.ExpectedVersion, write.Command!) is { } invalid) { answered.Add(VariantBulkWriteResult.Of(write.OfferId, invalid.Error!)); continue; }
                var edit = ChannelOfferEdits.Apply(db, tenantId, userId, offer, write.Command!, now);
                if (edit.Queued is { } send) queued.Add(send);
                answered.Add(VariantBulkWriteResult.Ok(write.OfferId, offer.Version));
            }
        }
        if (queued.Count > 0)
        {
            // Nothing below needs the tracker's automatic change detection (the save detects once): with it on, every read of
            // the jobs' Local view scanned every tracked row again.
            var detects = db.ChangeTracker.AutoDetectChangesEnabled;
            db.ChangeTracker.AutoDetectChangesEnabled = false;
            try { await StockProjectionOutbox.EnqueueOfferChangesAsync(db, tenantId, queued, now, cancellationToken); }
            finally { db.ChangeTracker.AutoDetectChangesEnabled = detects; }
        }
        if (BeforePriceSave is { } beforeSave) await beforeSave(cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return written;
    }

    // One panel price over the rows this chunk read, by the single write's rules (VariantDefaultPriceWrite).
    private static VariantBulkWriteResult WritePanelPrice(AppDbContext db, Guid tenantId, Guid userId, Guid variantId, VariantBulkPanelPrice price, string? reason, string correlationId, DateTimeOffset now,
        Dictionary<Guid, ProductVariant> variants, Dictionary<Guid, Product> products, Dictionary<Guid, int> variantCounts)
    {
        if (VersionRefusal(variantId, price.ExpectedVersion) is { } refusal) return refusal;
        var command = new UpdateVariantDefaultPricesCommand(price.ListPrice, price.SalePrice, reason);
        if (VariantDefaultPriceWrite.Refusal(command) is { } invalid) return VariantBulkWriteResult.Of(variantId, invalid.Error!);
        if (!variants.TryGetValue(variantId, out var variant)) return NotFound(variantId);
        if (variant.Version != price.ExpectedVersion) return VariantBulkWriteResult.Of(variantId, CatalogResults.Precondition<VariantDefaultPricesView>(variant.Version).Error!);
        var product = products[variant.ProductId];
        if (VariantDefaultPriceWrite.TooFine(variant, command) is { } tooFine) return VariantBulkWriteResult.Of(variantId, tooFine.Error!);
        if (VariantDefaultPriceWrite.Unchanged(variant, command)) return VariantBulkWriteResult.Ok(variantId, variant.Version);
        VariantDefaultPriceWrite.Apply(db, tenantId, userId, variant, product, variantCounts.GetValueOrDefault(product.Id) <= 1, command, correlationId, now);
        return VariantBulkWriteResult.Ok(variantId, variant.Version);
    }

    // The last way: each write of the chunk as its single request, in a scope of its own (the path of before 19 Dec 2026).
    private async Task WritePricesOneByOneAsync(Guid tenantId, Guid userId, IReadOnlyList<(VariantBulkWriteRow Row, int Index)> chunk, string? reason, string correlationId, Answers answers, CancellationToken cancellationToken)
    {
        var offerIds = chunk.SelectMany(x => x.Row.Offers ?? []).Select(x => x.OfferId).Distinct().ToArray();
        Dictionary<Guid, Guid> offerVariants;
        await using (var scope = scopes.CreateAsyncScope())
            offerVariants = offerIds.Length == 0 ? [] : await scope.ServiceProvider.GetRequiredService<AppDbContext>().ChannelOffers.AsNoTracking()
                .Where(x => x.TenantId == tenantId && offerIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.VariantId, cancellationToken);
        foreach (var (row, index) in chunk)
        {
            answers.Offers[index].Clear();
            if (row.PanelPrice is { } price)
            {
                var panel = answers.Panel[index] = VersionRefusal(row.VariantId, price.ExpectedVersion) ?? await RunSingleAsync(row.VariantId, async services =>
                {
                    var result = await services.GetRequiredService<ICatalogService>().UpdateVariantDefaultPricesAsync(tenantId, userId, row.VariantId, price.ExpectedVersion,
                        new UpdateVariantDefaultPricesCommand(price.ListPrice, price.SalePrice, reason), correlationId, cancellationToken);
                    return (result.Error, result.Value?.Version);
                }, cancellationToken);
                if (panel.Status != 200) continue;
            }
            foreach (var write in row.Offers ?? [])
                answers.Offers[index].Add(VersionRefusal(write.OfferId, write.ExpectedVersion)
                    ?? (offerVariants.GetValueOrDefault(write.OfferId) != row.VariantId ? NotFound(write.OfferId) : await RunSingleAsync(write.OfferId, async services =>
                    {
                        var result = await services.GetRequiredService<IInventoryService>().UpdateOfferAsync(tenantId, userId, write.OfferId, write.ExpectedVersion, write.Command!, cancellationToken);
                        return (result.Error, result.Value?.Version);
                    }, cancellationToken)));
        }
    }

    // A write in its own scope, as its single request would run: an argument it refuses answers 400 with the old endpoint's code
    // and words (RequestArgumentError), an unexpected failure answers that write alone (500, logged); the request being
    // aborted stops them all.
    private async Task<VariantBulkWriteResult> RunSingleAsync(Guid id, Func<IServiceProvider, Task<(ServiceError? Error, long? Version)>> write, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var (error, version) = await write(scope.ServiceProvider);
            return error is null ? VariantBulkWriteResult.Ok(id, version) : VariantBulkWriteResult.Of(id, error);
        }
        catch (ArgumentException exception)
        {
            // The code and words the old endpoint's single writes answered (RequestArgumentError, the group's argument answer).
            if (!RequestArgumentError.IsRequestCheck(exception)) logger.LogError(exception, "Variant bulk write {Id} refused an argument", id);
            var (code, message) = RequestArgumentError.From(exception);
            return new(id, 400, code, message, null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogError(exception, "Variant bulk write {Id} failed", id);
            return new(id, 500, "INTERNAL_ERROR", "Beklenmeyen bir hata oluştu; yeniden deneyin.", null);
        }
    }

    // A version the single request would refuse before reading: none is the missing If-Match (428), below 1 the malformed one.
    private static VariantBulkWriteResult? VersionRefusal(Guid id, long expectedVersion) => expectedVersion switch
    {
        0 => new(id, 428, "PRECONDITION_REQUIRED", "Kayıt, sürümü belirtilmeden değiştirilemez; sayfayı yenileyip yeniden deneyin.", null),
        < 0 => new(id, 400, "INVALID_ETAG", "İstekteki kayıt sürümü okunamadı; sayfayı yenileyip yeniden deneyin.", null),
        _ => null
    };

    private static VariantBulkWriteResult NotFound(Guid id) => VariantBulkWriteResult.Of(id, CatalogResults.NotFound<object>().Error!);
}
