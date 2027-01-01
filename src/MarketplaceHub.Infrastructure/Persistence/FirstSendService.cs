using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// The first automatic price and stock send of a new store (PlatformConnection.FirstSendState), led on from what is stored
// (SchedulerLeaderLoops.RunConnectionOpeningsAsync):
//   ORDERS    the first order read has not succeeded yet: what was sold before it is not in the panel's stock;
//   PRODUCTS  the store's products have not been read yet, or are being read; where the panel has products, the panel matches them itself (MatchAsync);
//   SCHEDULED everything is read. The owner got a notice with the numbers and has FirstSendPolicy.Notice to switch the sending off, or starts
//             it at once; a product read started meanwhile goes back to PRODUCTS. With a price that would go far off (FirstSendPolicy.FarOff)
//             or a store it would empty (FirstSendPolicy.Empties) it has no hour: only its owner starts it;
//   STARTING  the two switches are on and the full stock and price check, which is the first send, is queued.
//   OFF       its owner switched the sending off before that, by any switch: nothing is led on until it is switched on again (then ORDERS).
// Until STARTING the two rows are off, so no path sends a price or a stock by itself. A failed read keeps it waiting: it never ends by time.
public sealed class FirstSendService(AppDbContext db, IFullStockReconcileService stockChecks, TimeProvider timeProvider, ILogger<FirstSendService> logger) : IFirstSendService
{
    private static readonly TimeZoneInfo Istanbul = DashboardReadService.ResolveTimezone("Europe/Istanbul");
    private static readonly JobStatus[] Open = [JobStatus.Pending, JobStatus.Leased, JobStatus.RetryScheduled];
    private static readonly string[] ProductReads = [MarketplaceJobTypes.ProductSync, MarketplaceJobTypes.ShopifyProductSync, MarketplaceJobTypes.HepsiburadaProductSync];
    private static readonly string[] Imports = [.. ProductReads, MarketplaceJobTypes.CatalogStructureImport];

    // Runs in a scope of the tenant (CreateTenantScope).
    public async Task AdvanceAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        if (await StepAsync(tenantId, connectionId, startNow: false, null, cancellationToken) == FirstSendStates.Starting) await QueueAsync(tenantId, connectionId, cancellationToken);
    }

    public async Task<ServiceResult<FirstSendView>> GetAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId && x.Status != ConnectionStatus.Deleted, cancellationToken);
        if (connection is null) return NotFound();
        if (connection.Status != ConnectionStatus.Active || !FirstSendStates.Waits(connection.FirstSendState))
            return ServiceResult<FirstSendView>.Fail(FirstSendPolicy.NotReadyCode, "Bu mağazada bekleyen bir ilk gönderim yok.", 409);
        // Before the products are read there is nothing true to count.
        return ServiceResult<FirstSendView>.Ok(connection.FirstSendState == FirstSendStates.Scheduled
            ? View(connection, await ChangesAsync(connection, cancellationToken)) : new(connection.FirstSendState!, null));
    }

    public async Task<ServiceResult<FirstSendView>> StartAsync(Guid tenantId, Guid connectionId, Guid actorUserId, CancellationToken cancellationToken)
    {
        if (!await db.PlatformConnections.AnyAsync(x => x.TenantId == tenantId && x.Id == connectionId && x.Status != ConnectionStatus.Deleted, cancellationToken)) return NotFound();
        if (await StepAsync(tenantId, connectionId, startNow: true, actorUserId, cancellationToken) != FirstSendStates.Starting)
            return ServiceResult<FirstSendView>.Fail(FirstSendPolicy.NotReadyCode, "İlk gönderim şu an başlatılamıyor; önce mağazanın sipariş ve ürün okuması bitmeli.", 409);
        await QueueAsync(tenantId, connectionId, cancellationToken);
        return ServiceResult<FirstSendView>.Ok(new(FirstSendStates.Starting, null));
    }

    // One step under the connection's lock, so a switch turned off at the same moment wins or finds the send started. The state it leaves.
    private async Task<string?> StepAsync(Guid tenantId, Guid connectionId, bool startNow, Guid? actorUserId, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        var now = timeProvider.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // A tenant being reopened reads its orders again first (TenantReopening).
        if (await TenantReopening.Locked(db, tenantId).AsNoTracking().SingleOrDefaultAsync(cancellationToken) is not { Status: not RecordStatus.Disabled, SendHeldSince: null }) return null;
        var connection = (await db.PlatformConnections.FromSql($"SELECT * FROM integration.platform_connections WHERE \"TenantId\" = {tenantId} AND \"Id\" = {connectionId} FOR NO KEY UPDATE").ToListAsync(cancellationToken)).SingleOrDefault();
        if (connection is not { Status: ConnectionStatus.Active, FirstSendState: { } before } || before == FirstSendStates.Off) return null;
        if (startNow && before != FirstSendStates.Scheduled) return before == FirstSendStates.Starting ? before : null;
        // Switched off in between by a way that does not say so here: nothing is started for its owner.
        if (!ConnectionSettings.ExternalWritesEnabled(connection.SettingsJson)) (connection.FirstSendState, connection.FirstSendAt) = (FirstSendStates.Off, null);
        else if (before != FirstSendStates.Starting) await JudgeAsync(connection, startNow, actorUserId, now, cancellationToken);
        if (connection.FirstSendState != before || db.ChangeTracker.HasChanges())
        {
            connection.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return connection.FirstSendState;
    }

    private async Task JudgeAsync(PlatformConnection connection, bool startNow, Guid? actorUserId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (connection.FirstSendState == FirstSendStates.Orders)
        {
            if (!await ActivationBootstrap.OrdersReadAsync(db, connection.TenantId, connection.Id, cancellationToken)) return;
            connection.FirstSendState = FirstSendStates.Products;
        }
        if (!await ProductsReadAsync(connection, cancellationToken))
        {
            // A store reset after its orders were read (Tam Sıfırlama) has neither list any more: it waits for its orders again.
            var ordersRead = await ActivationBootstrap.OrdersReadAsync(db, connection.TenantId, connection.Id, cancellationToken);
            (connection.FirstSendState, connection.FirstSendAt) = (ordersRead ? FirstSendStates.Products : FirstSendStates.Orders, null);
            if (!ordersRead) return;
            await MatchAsync(connection, now, cancellationToken);
            return;
        }
        if (connection.FirstSendState == FirstSendStates.Products)
        {
            // A linked product without an offer goes at the panel price (owner, 18 Nov 2026), as when the switches are turned on by hand.
            await PanelPriceOffers.OpenAsync(db, connection.TenantId, connection.Id, connection.PlatformCode, null, now, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            var changes = await ChangesAsync(connection, cancellationToken);
            // Nothing linked yet: the store is still being matched by hand.
            if (changes.Planned == 0) return;
            if (changes.Products == 0)
            {
                await SwitchOnAsync(connection, null, now, cancellationToken);
                (connection.FirstSendState, connection.FirstSendAt) = (null, null);
                return;
            }
            (connection.FirstSendState, connection.FirstSendAt) = (FirstSendStates.Scheduled, changes.Hold is null ? now + FirstSendPolicy.Notice : null);
            await NoticeAsync(connection, changes, now, cancellationToken);
            return;
        }
        if (!startNow)
        {
            if (connection.FirstSendAt is not { } due || now < due) return;
            // The prices and the stock may have changed in that hour.
            if (await ChangesAsync(connection, cancellationToken) is { Hold: not null } changes)
            {
                connection.FirstSendAt = null;
                await NoticeAsync(connection, changes, now, cancellationToken);
                return;
            }
        }
        await SwitchOnAsync(connection, actorUserId, now, cancellationToken);
        // The time names this start (QueueAsync): one called off and switched on again is another.
        (connection.FirstSendState, connection.FirstSendAt) = (FirstSendStates.Starting, now);
    }

    // The store's last read of its product list succeeded and none is open, whichever button started it. A product fetched by its code alone
    // (and its later tries) is not the list, a mapping preview writes nothing and
    // a read of the options alone brings no price or stock.
    private async Task<bool> ProductsReadAsync(PlatformConnection connection, CancellationToken cancellationToken)
    {
        var jobs = await db.IntegrationJobs.AsNoTracking()
            .Where(job => job.TenantId == connection.TenantId && job.ConnectionId == connection.Id && Imports.Contains(job.JobType) && job.Status != JobStatus.Cancelled)
            .OrderByDescending(job => job.CreatedAt).ThenByDescending(job => job.Id).Select(job => new { job.JobType, job.Status, job.PayloadJson }).ToListAsync(cancellationToken);
        if (jobs.Any(job => Open.Contains(job.Status) && ReadsList(job.PayloadJson))) return false;
        return jobs.FirstOrDefault(job => ProductReads.Contains(job.JobType) && ReadsList(job.PayloadJson))?.Status == JobStatus.Succeeded;
    }

    // A store connected where the panel has products already, or filled from the panel, has no product list to pull: nothing would ever read it,
    // and its links, offers and first send would wait for a button (31 Dec 2026). The panel presses Ürün Eşleme itself: it links what the store
    // lists of the panel's products and changes no product, price or stock. Not while products are still being read for any store of the firm,
    // again a day after a list read that failed, and never again once somebody cancelled one.
    private async Task MatchAsync(PlatformConnection connection, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var tenantId = connection.TenantId;
        if (!ActiveIntegrationScope.IsMarketplace(connection.PlatformCode)
            || await db.IntegrationJobs.AnyAsync(job => job.TenantId == tenantId && Imports.Contains(job.JobType) && Open.Contains(job.Status), cancellationToken)) return;
        var reads = await db.IntegrationJobs.AsNoTracking()
            .Where(job => job.TenantId == tenantId && job.ConnectionId == connection.Id && ProductReads.Contains(job.JobType) && job.CreatedAt > now - FirstSendPolicy.MatchAgain).Select(job => job.PayloadJson).ToListAsync(cancellationToken);
        if (reads.Any(ReadsList)
            || await db.IntegrationJobs.AnyAsync(job => job.TenantId == tenantId && job.ConnectionId == connection.Id && job.Status == JobStatus.Cancelled && job.JobDedupKey.StartsWith(FirstSendPolicy.MatchKey), cancellationToken)
            || !await db.Products.AnyAsync(product => product.TenantId == tenantId && product.Status == ProductStatus.Active && product.ArchivedAt == null, cancellationToken)) return;
        var type = MarketplaceJobTypes.ForPlatform(connection.PlatformCode, MarketplaceJobTypes.ProductSync);
        var key = $"{FirstSendPolicy.MatchKey}{connection.Id:N}:{now.ToUnixTimeMilliseconds()}";
        JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, connection.Id, type, JsonSerializer.Serialize(new { connectionId = connection.Id, mappingOnly = true }), key, key, now)
        { Priority = JobPriorityPolicy.For(type, userInitiated: false) });
    }

    private static bool ReadsList(string payload) =>
        ManualReadWait.Text(payload, "productLookup") is null && !ManualReadWait.Flag(payload, ProductImportScanPolicy.MappingPreviewFlag) && !ManualReadWait.Flag(payload, "optionsOnly");

    private async Task SwitchOnAsync(PlatformConnection connection, Guid? actorUserId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        string[] writes = [MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock];
        foreach (var row in await db.ConnectionSyncPolicies.Where(row => row.TenantId == connection.TenantId && row.ConnectionId == connection.Id && writes.Contains(row.ResourceType) && !row.Enabled).ToListAsync(cancellationToken))
        {
            (row.Enabled, row.EnabledAt) = (true, now);
            row.BumpVersion();
        }
        await FullStockReconcileRuns.EnsureDefaultScheduleAsync(db, connection.TenantId, connection.Id, connection.PlatformCode, now, cancellationToken);
        NewStoreWrites.Audit(db, connection, "otomatik fiyat ve stok gönderimi başladı (ilk okuma bitti)", now, actorUserId);
    }

    // The same run comes back by its key, so a restart in between starts it once.
    private async Task QueueAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        var starting = db.PlatformConnections.Where(x => x.TenantId == tenantId && x.Id == connectionId && x.FirstSendState == FirstSendStates.Starting);
        if (await starting.AsNoTracking().Select(x => new { x.FirstSendAt }).SingleOrDefaultAsync(cancellationToken) is not { } start) return;
        var key = $"first-send:{connectionId:N}:{start.FirstSendAt?.UtcTicks}";
        var result = await stockChecks.StartAsync(tenantId, null, new FullStockReconcileRequest([connectionId]), key, key, cancellationToken);
        // Another check runs already: it was started after the switches came on or it is over soon, and this one follows it.
        if (result.Error?.Code == FullStockReconcilePolicy.AlreadyRunningCode) return;
        if (result.Error is { } error) logger.LogInformation("First send of connection {ConnectionId}: no stock and price check was started ({Code})", connectionId, error.Code);
        db.ChangeTracker.Clear();
        if (await starting.SingleOrDefaultAsync(cancellationToken) is not { } connection) return;
        (connection.FirstSendState, connection.FirstSendAt) = (null, null);
        connection.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
    }

    // Planned: the variants the send carries. Products and the counts after it: distinct products.
    internal sealed record Changes(int Planned, int Products, int Price, int Stock, int SoldOut, IReadOnlyList<FirstSendItemView> Items, string? Hold);

    // What the first send writes against what the panel last read from the marketplace, by the send's own plan. An unknown value counts as a
    // change: the owner is told rather too much than too little.
    internal async Task<Changes> ChangesAsync(PlatformConnection connection, CancellationToken cancellationToken)
    {
        var tenantId = connection.TenantId;
        var plan = await FullStockReconcileRuns.PlanAsync(db, tenantId, connection, cancellationToken);
        if (plan.Lines.Count == 0) return new(0, 0, 0, 0, 0, [], null);
        var variantIds = plan.Lines.Select(line => line.VariantId).ToArray();
        var variants = await (from variant in db.ProductVariants.AsNoTracking()
                              join product in db.Products.AsNoTracking() on new { variant.TenantId, variant.ProductId } equals new { product.TenantId, ProductId = product.Id }
                              where variant.TenantId == tenantId && variantIds.Contains(variant.Id)
                              select new { variant.Id, variant.ProductId, product.Title }).ToDictionaryAsync(x => x.Id, cancellationToken);
        // An offer read from the marketplace keeps its price there as the last known one, or has it as its own; one the panel opened knows none.
        var prices = await db.ChannelOffers.AsNoTracking().Where(offer => offer.TenantId == tenantId && offer.ConnectionId == connection.Id && variantIds.Contains(offer.VariantId))
            .Select(offer => new
            {
                offer.VariantId,
                offer.LastSentSalePrice,
                offer.LastSentQuantity,
                Opened = db.ChannelPriceHistory.Any(entry => entry.TenantId == tenantId && entry.OfferId == offer.Id && entry.Reason == PanelPriceOffers.Reason)
            }).ToDictionaryAsync(offer => offer.VariantId, cancellationToken);
        var stock = await ReadStockAsync(connection, variantIds, cancellationToken);
        var items = new List<FirstSendItemView>();
        var (onSale, emptied) = (0, 0);
        foreach (var line in plan.Lines)
        {
            if (!variants.TryGetValue(line.VariantId, out var variant)) continue;
            var offer = prices.GetValueOrDefault(line.VariantId);
            var priceBefore = offer?.LastSentSalePrice ?? (offer is { Opened: false } ? line.SalePrice : null);
            var stockBefore = offer?.LastSentQuantity ?? (stock.TryGetValue(line.VariantId, out var read) ? read : null);
            var item = new FirstSendItemView(variant.ProductId, variant.Id, variant.Title, line.Sku, priceBefore, line.SalePrice, stockBefore, line.Quantity);
            if (ChangesPrice(item) || ChangesStock(item)) items.Add(item);
            if (stockBefore == 0) continue;
            onSale++;
            if (line.Quantity == 0) emptied++;
        }
        var farOff = Products(items.Where(FarOff));
        string[] holds = [
            .. farOff > 0 ? [$"{farOff} ürünün fiyatı yarıdan aza düşüyor ya da iki katını aşıyor."] : Array.Empty<string>(),
            .. FirstSendPolicy.Empties(onSale, emptied) ? [$"Mağazadaki {onSale} bedenin {emptied} tanesi tükenecek."] : Array.Empty<string>()];
        return new(plan.Lines.Count, Products(items), Products(items.Where(ChangesPrice)), Products(items.Where(ChangesStock)), Products(items.Where(SellsOut)),
            [.. items.OrderBy(item => FarOff(item) ? 0 : ChangesPrice(item) ? 1 : SellsOut(item) ? 2 : 3).ThenBy(item => item.ProductName, StringComparer.Ordinal).ThenBy(item => item.Sku, StringComparer.Ordinal)],
            holds.Length == 0 ? null : string.Join(" ", holds));

        static int Products(IEnumerable<FirstSendItemView> items) => items.Select(item => item.ProductId).Distinct().Count();
    }

    private static bool ChangesPrice(FirstSendItemView item) => item.Price is { } price && item.PriceBefore != price;
    private static bool FarOff(FirstSendItemView item) => FirstSendPolicy.FarOff(item.PriceBefore, item.Price);
    private static bool ChangesStock(FirstSendItemView item) => item.StockBefore != item.Stock;
    private static bool SellsOut(FirstSendItemView item) => ChangesStock(item) && item.Stock == 0;

    // For an offer that knows none (FirstSendObservations): the stock the store's own last product read saw. The stock card keeps one number for all stores, so a number read while, or after,
    // another store's products were read is not this store's.
    private async Task<Dictionary<Guid, decimal>> ReadStockAsync(PlatformConnection connection, Guid[] variantIds, CancellationToken cancellationToken)
    {
        var reads = await db.IntegrationJobs.AsNoTracking()
            .Where(job => job.TenantId == connection.TenantId && ProductReads.Contains(job.JobType) && job.StartedAt != null)
            .Select(job => new { job.ConnectionId, job.StartedAt, job.CompletedAt, job.Status, job.CreatedAt }).ToListAsync(cancellationToken);
        if (reads.Where(read => read.ConnectionId == connection.Id && read.Status == JobStatus.Succeeded).MaxBy(read => read.CreatedAt) is not { StartedAt: { } from, CompletedAt: { } to }) return [];
        var others = reads.Where(read => read.ConnectionId != connection.Id && (read.CompletedAt ?? DateTimeOffset.MaxValue) >= from).Select(read => read.StartedAt!.Value).DefaultIfEmpty(DateTimeOffset.MaxValue).Min();
        var until = others < to ? others : to;
        return await db.InventoryItems.AsNoTracking()
            .Where(item => item.TenantId == connection.TenantId && item.LocationCode == "MAIN" && variantIds.Contains(item.VariantId) && item.ObservedRemoteQuantity != null && item.ObservedRemoteAt >= from && item.ObservedRemoteAt <= until)
            .ToDictionaryAsync(item => item.VariantId, item => item.ObservedRemoteQuantity!.Value, cancellationToken);
    }

    private static FirstSendView View(PlatformConnection connection, Changes changes) =>
        new(connection.FirstSendState!, connection.FirstSendAt, changes.Products, changes.Price, changes.Stock, changes.SoldOut,
            [.. changes.Items.Take(FirstSendPolicy.ShownItems)], Math.Max(0, changes.Items.Count - FirstSendPolicy.ShownItems), changes.Hold);

    private async Task NoticeAsync(PlatformConnection connection, Changes changes, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var at = connection.FirstSendAt is { } due ? TimeZoneInfo.ConvertTime(due, Istanbul).ToString("HH:mm", CultureInfo.InvariantCulture) : null;
        await ServerNotices.WriteAsync(db, new ServerNotices.Notice(connection.TenantId, $"{ReactivationCatchUpPolicy.KeyPrefix}first-send:{connection.Id:N}:{now.UtcTicks}", PanelNotificationSeverities.Warning, "CONNECTION",
            $"{connection.DisplayName}: {(at is null ? "ilk gönderim onayınızı bekliyor" : $"ilk gönderim başlıyor ({at})")}",
            $"Siparişler ve ürünler okundu. {changes.Price} ürünün fiyatı, {changes.Stock} ürünün stoğu panele göre değişecek"
                + $"{(changes.SoldOut > 0 ? $"; {changes.SoldOut} üründe tükenen beden olacak" : "")}. "
                + (at is null ? $"{changes.Hold} Bu yüzden kendiliğinden başlamaz; listeye bakıp başlatın ya da kapatın."
                    : "Listeye bakıp hemen başlatabilir ya da kapatabilirsiniz."),
            $"/integrations?baglanti={connection.Id}&sekme=yaz", "Listeye Bak", connection.PlatformCode, connection.DisplayName, At: now), ServerNotices.Repeat.Keep, cancellationToken);
    }

    private static ServiceResult<FirstSendView> NotFound() => ServiceResult<FirstSendView>.Fail("RESOURCE_NOT_FOUND", "Bağlantı bulunamadı.", 404);
}
