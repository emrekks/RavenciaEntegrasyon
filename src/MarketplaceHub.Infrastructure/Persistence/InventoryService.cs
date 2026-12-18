using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class InventoryService(AppDbContext db, CursorCodec cursors, TimeProvider timeProvider, IConfiguration configuration) : IInventoryService
{
    private const string SalePriceRequired = "Satış fiyatı sıfırdan büyük olmalıdır.";

    public async Task<PageResult<InventoryItemView>> ListAsync(Guid tenantId, int limit, string? after, CancellationToken cancellationToken)
    {
        var afterId = Decode(after);
        var query = from item in db.InventoryItems.AsNoTracking()
                    join variant in db.ProductVariants.AsNoTracking() on new { item.TenantId, Id = item.VariantId } equals new { variant.TenantId, variant.Id }
                    where item.TenantId == tenantId && (afterId == Guid.Empty || item.Id.CompareTo(afterId) > 0)
                    orderby item.Id
                    select new InventoryItemView(item.Id, item.VariantId, variant.Sku, item.LocationCode, item.OnHand, item.Reserved, item.Available,
                        item.ProjectionVersion, item.ReconciledAt, item.Version, item.ObservedRemoteQuantity, item.ObservedRemoteAt);
        var rows = await query.Take(limit + 1).ToListAsync(cancellationToken);
        return Page(rows, limit, x => x.Id);
    }

    public async Task<ServiceResult<InventoryItemView>> AdjustAsync(Guid tenantId, Guid userId, Guid variantId, StockAdjustmentCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        if (command.QuantityDelta == 0) return Invalid<InventoryItemView>("quantityDelta", "Stok düzeltme miktarı sıfır olamaz.");
        if (string.IsNullOrWhiteSpace(command.Reason) || string.IsNullOrWhiteSpace(command.SourceEventId)) return Invalid<InventoryItemView>("reason", "Reason ve sourceEventId zorunludur.");
        if (await ReplayAsync(tenantId, idempotencyKey, cancellationToken) is { } replay) return replay;
        return await SerializableWriteRetry.RunAsync(db, token => AdjustOnceAsync(tenantId, userId, variantId, command, idempotencyKey, correlationId, token), StockWriteCollided, cancellationToken);
    }

    // K6: a stock write that kept colliding with the worker's order and reservation writes wrote nothing.
    private static ServiceResult<InventoryItemView> StockWriteCollided() =>
        ServiceResult<InventoryItemView>.Fail("STOCK_CHANGED", "Stok aynı anda başka bir işlemle (ör. yeni sipariş) değiştiği için kaydedilemedi. Sayfayı yenileyip tekrar deneyin.", 409);

    private async Task<ServiceResult<InventoryItemView>> AdjustOnceAsync(Guid tenantId, Guid userId, Guid variantId, StockAdjustmentCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var item = await db.InventoryItems.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.VariantId == variantId && x.LocationCode == "MAIN", cancellationToken);
        if (item is null) return NotFound<InventoryItemView>();
        if (StockMovementWriter.NextOnHand(item.OnHand, command.QuantityDelta, StockMovementRounding.OnHandAndLedger) < 0) return Conflict<InventoryItemView>("NEGATIVE_STOCK_REJECTED", "MAIN stok miktarı negatif olamaz.");
        item.Reserved = await db.StockReservations.Where(x => x.TenantId == tenantId && x.InventoryItemId == item.Id && x.Status == ReservationStatus.Active).SumAsync(x => (decimal?)x.Quantity, cancellationToken) ?? 0;
        var now = timeProvider.GetUtcNow();
        var change = StockMovementWriter.Move(db, item, command.QuantityDelta, StockMovementRounding.OnHandAndLedger,
            ManualSource(userId, command.Reason, command.SourceEventId, idempotencyKey, correlationId, now),
            $"manual:{command.SourceEventId.Trim()}");
        await StockMovementWriter.CloseShortfallNoticesAsync(db, tenantId, [item.Id], now, cancellationToken);
        // The new stock goes to every connection selling the variant, committed with the adjustment.
        await StockProjectionOutbox.EnqueueAsync(db, tenantId, [change], now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var sku = await db.ProductVariants.Where(x => x.TenantId == tenantId && x.Id == item.VariantId).Select(x => x.Sku).SingleAsync(cancellationToken);
        return ServiceResult<InventoryItemView>.Ok(Map(item, sku));
    }

    // A manual stock write sent again under its key answers with the item as it is now. A key another movement (a return
    // restock, an order row) already holds is refused: before, it was answered as done and the stock never changed
    // (SIPARIS-STOK-8).
    private async Task<ServiceResult<InventoryItemView>?> ReplayAsync(Guid tenantId, string idempotencyKey, CancellationToken cancellationToken)
    {
        var existing = await db.StockLedgerEntries.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.IdempotencyKey == idempotencyKey, cancellationToken);
        if (existing is null) return null;
        if (existing.MovementType != ManualMovementType)
            return ServiceResult<InventoryItemView>.Fail("IDEMPOTENCY_KEY_REUSED", "Bu istek anahtarı başka bir stok hareketinde kullanılmış; stok değiştirilmedi. Sayfayı yenileyip tekrar deneyin.", 409);
        var prior = await FindItemAsync(tenantId, existing.InventoryItemId, cancellationToken);
        return prior is null ? NotFound<InventoryItemView>() : ServiceResult<InventoryItemView>.Ok(prior);
    }

    private const string ManualMovementType = "MANUAL_ADJUSTMENT";

    private static StockLedgerSource ManualSource(Guid userId, string reason, string sourceEventId, string idempotencyKey, string correlationId, DateTimeOffset now) =>
        new(ManualMovementType, "MANUAL", reason.Trim(), sourceEventId.Trim(), idempotencyKey, now, now, correlationId, userId);

    // W2/W3/W18: the panel sends the stock the user typed together with the stock the user saw. The change is
    // applied only while MAIN on-hand still equals that value, so a sale, return or another tab in between is
    // never overwritten by a delta computed against a stale number (409 STOCK_CHANGED instead).
    public async Task<ServiceResult<InventoryItemView>> SetOnHandAsync(Guid tenantId, Guid userId, Guid variantId, StockSetCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        if (command.OnHand < 0) return Invalid<InventoryItemView>("onHand", "Stok negatif olamaz.");
        if (command.OnHand > 1_000_000_000m) return Invalid<InventoryItemView>("onHand", "Stok miktarı çok büyük.");
        // Stock is a count of pieces: a fraction (a "1.250" read as 1.25, a typo) is refused, never rounded or stored.
        if (command.OnHand != decimal.Truncate(command.OnHand)) return Invalid<InventoryItemView>("onHand", "Stok tam sayı olmalıdır; kesirli bir stok girilemez.");
        if (string.IsNullOrWhiteSpace(command.Reason) || string.IsNullOrWhiteSpace(command.SourceEventId)) return Invalid<InventoryItemView>("reason", "Reason ve sourceEventId zorunludur.");
        if (await ReplayAsync(tenantId, idempotencyKey, cancellationToken) is { } replay) return replay;
        return await SerializableWriteRetry.RunAsync(db, token => SetOnHandOnceAsync(tenantId, userId, variantId, command, idempotencyKey, correlationId, token), StockWriteCollided, cancellationToken);
    }

    // Run again by SetOnHandAsync after a collision: the compare-and-set then reads the fresh on-hand, so a sale in
    // between still ends in 409 STOCK_CHANGED and only a change that left the on-hand alone (a reservation) is retried.
    private async Task<ServiceResult<InventoryItemView>> SetOnHandOnceAsync(Guid tenantId, Guid userId, Guid variantId, StockSetCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var item = await db.InventoryItems.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.VariantId == variantId && x.LocationCode == "MAIN", cancellationToken);
        if (item is null) return NotFound<InventoryItemView>();
        var target = decimal.Round(command.OnHand, 4, MidpointRounding.ToEven);
        var sku = await db.ProductVariants.Where(x => x.TenantId == tenantId && x.Id == item.VariantId).Select(x => x.Sku).SingleAsync(cancellationToken);
        if (item.OnHand == target)
        {
            await transaction.CommitAsync(cancellationToken);
            return ServiceResult<InventoryItemView>.Ok(Map(item, sku));
        }
        if (item.OnHand != decimal.Round(command.ExpectedOnHand, 4, MidpointRounding.ToEven))
            return ServiceResult<InventoryItemView>.Fail("STOCK_CHANGED", $"Stok başka bir işlemle değişti; güncel stok {item.OnHand.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)}. Sayfayı yenileyip tekrar deneyin.", 409);
        item.Reserved = await db.StockReservations.Where(x => x.TenantId == tenantId && x.InventoryItemId == item.Id && x.Status == ReservationStatus.Active).SumAsync(x => (decimal?)x.Quantity, cancellationToken) ?? 0;
        var now = timeProvider.GetUtcNow();
        var change = StockMovementWriter.SetOnHand(db, item, target, ManualSource(userId, command.Reason, command.SourceEventId, idempotencyKey, correlationId, now), $"manual:{command.SourceEventId.Trim()}");
        await StockMovementWriter.CloseShortfallNoticesAsync(db, tenantId, [item.Id], now, cancellationToken);
        await StockProjectionOutbox.EnqueueAsync(db, tenantId, [change], now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ServiceResult<InventoryItemView>.Ok(Map(item, sku));
    }

    public async Task<ServiceResult<ChannelOfferView>> GetOfferAsync(Guid tenantId, Guid id, CancellationToken cancellationToken)
    {
        var offer = await db.ChannelOffers.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken);
        return offer is null ? NotFound<ChannelOfferView>() : ServiceResult<ChannelOfferView>.Ok(Map(offer));
    }

    public async Task<ServiceResult<ChannelOfferView>> UpsertOfferAsync(Guid tenantId, Guid userId, UpsertChannelOfferCommand command, CancellationToken cancellationToken)
    {
        var existing = await db.ChannelOffers.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == command.ConnectionId && x.VariantId == command.VariantId, cancellationToken);
        if (existing is not null)
        {
            // CAT-02: a POST creates. An offer already on this channel is changed only by PATCH at the version the screen
            // loaded, so a screen that did not know of it (or holds an older price) never overwrites a newer price. The same
            // values sent again (a retried create) are no conflict; at most the "Özel Fiyat" choice is stored.
            var change = ChannelOfferChangePolicy.Classify(existing,
                decimal.Round(command.ListPrice, 4, MidpointRounding.ToEven), decimal.Round(command.SalePrice, 4, MidpointRounding.ToEven),
                command.Currency.Trim().ToUpperInvariant(), decimal.Round(command.VatRate, 4, MidpointRounding.ToEven),
                command.VatInclusion.Trim().ToUpperInvariant(), command.RoundingMode.Trim().ToUpperInvariant(),
                decimal.Round(command.SafetyStock, 4, MidpointRounding.ToEven), command.Status.Trim());
            if (change.Any)
                return ServiceResult<ChannelOfferView>.Fail("CHANNEL_OFFER_EXISTS", "Bu varyantın bu kanalda fiyatı başka bir işlemle eklenmiş, ekrandaki fiyat güncel değil. Sayfayı yenileyip tekrar deneyin.", 409);
            return await UpdateOfferAsync(tenantId, userId, existing.Id, existing.Version,
                new(command.ListPrice, command.SalePrice, command.Currency, command.VatRate, command.VatInclusion, command.RoundingMode,
                    command.SafetyStock, command.Status, command.Reason, command.FollowsPanelPrice),
                cancellationToken);
        }

        var connectionExists = await db.PlatformConnections.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == command.ConnectionId, cancellationToken);
        var variantExists = await db.ProductVariants.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == command.VariantId, cancellationToken);
        if (!connectionExists || !variantExists) return Invalid<ChannelOfferView>(!connectionExists ? "connectionId" : "variantId", "Bağlantı veya varyant bulunamadı.");
        // W-3: no marketplace takes a sale price of zero (every composer refuses it), so it is not stored either.
        if (command.SalePrice <= 0) return Invalid<ChannelOfferView>("salePrice", SalePriceRequired);
        if (command.ListPrice < 0 || command.SalePrice < 0 || command.ListPrice < command.SalePrice) return Invalid<ChannelOfferView>("salePrice", "Fiyatlar negatif olamaz ve liste fiyatı satış fiyatından küçük olamaz.");
        var currency = command.Currency.Trim().ToUpperInvariant();
        try { _ = Money.Create(command.SalePrice, currency); } catch (ArgumentException) { return Invalid<ChannelOfferView>("currency", "Currency üç büyük harften oluşmalıdır."); }
        if (command.SafetyStock < 0 || command.VatRate < 0) return Invalid<ChannelOfferView>("safetyStock", "Güvenlik stoğu ve KDV negatif olamaz.");
        if (string.IsNullOrWhiteSpace(command.Reason) || string.IsNullOrWhiteSpace(command.VatInclusion)
            || string.IsNullOrWhiteSpace(command.RoundingMode)
            || string.IsNullOrWhiteSpace(command.Status)) return Invalid<ChannelOfferView>("reason",
            "Fiyat değişikliği nedeni ve teklif politikası alanları zorunludur.");
        if (ValidatePricing(command.VatInclusion, command.RoundingMode, command.VatRate) is { } pricingError) return pricingError;

        var offer = new ChannelOffer
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = command.ConnectionId,
            VariantId = command.VariantId,
            ListPrice = decimal.Round(command.ListPrice, 4, MidpointRounding.ToEven),
            SalePrice = decimal.Round(command.SalePrice, 4, MidpointRounding.ToEven),
            Currency = currency,
            VatRate = decimal.Round(command.VatRate, 4, MidpointRounding.ToEven),
            VatInclusion = command.VatInclusion.Trim().ToUpperInvariant(),
            RoundingMode = command.RoundingMode.Trim().ToUpperInvariant(),
            SafetyStock = decimal.Round(command.SafetyStock, 4, MidpointRounding.ToEven),
            Status = command.Status.Trim(),
            FollowsPanelPrice = command.FollowsPanelPrice,
            PriceVersion = 1,
            Version = 1
        };
        db.ChannelOffers.Add(offer);
        db.ChannelPriceHistory.Add(new ChannelPriceHistory
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            OfferId = offer.Id,
            PriceVersion = 1,
            ListPrice = offer.ListPrice,
            SalePrice = offer.SalePrice,
            Currency = offer.Currency,
            Reason = command.Reason.Trim(),
            ActorSource = $"USER:{userId:D}",
            EffectiveAt = timeProvider.GetUtcNow()
        });
        // E: the new price goes to the offer's connection when its automatic writes are on, committed with the edit.
        await StockProjectionOutbox.EnqueuePriceChangesAsync(db, tenantId, [offer], timeProvider.GetUtcNow(), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<ChannelOfferView>.Ok(Map(offer));
    }

    public async Task<ServiceResult<ChannelOfferView>> UpdateOfferAsync(Guid tenantId, Guid userId, Guid id, long expectedVersion, UpdateChannelOfferCommand command, CancellationToken cancellationToken)
    {
        var offer = await db.ChannelOffers.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken);
        if (offer is null) return NotFound<ChannelOfferView>();
        if (offer.Version != expectedVersion) return ServiceResult<ChannelOfferView>.Fail("CONCURRENCY_CONFLICT", "Kayıt siz düzenlerken başka bir işlemle güncellendi. Sayfayı yenileyip tekrar deneyin.", 412);
        if (command.SalePrice <= 0) return Invalid<ChannelOfferView>("salePrice", SalePriceRequired);
        if (command.ListPrice < 0 || command.SalePrice < 0 || command.ListPrice < command.SalePrice) return Invalid<ChannelOfferView>("salePrice", "Fiyatlar negatif olamaz ve listPrice salePrice değerinden küçük olamaz.");
        var currency = command.Currency.Trim().ToUpperInvariant();
        try { _ = Money.Create(command.SalePrice, currency); } catch (ArgumentException) { return Invalid<ChannelOfferView>("currency", "Currency üç büyük harften oluşmalıdır."); }
        if (command.SafetyStock < 0 || command.VatRate < 0) return Invalid<ChannelOfferView>("safetyStock", "Safety stock ve VAT negatif olamaz.");
        if (string.IsNullOrWhiteSpace(command.Reason) || string.IsNullOrWhiteSpace(command.VatInclusion)
            || string.IsNullOrWhiteSpace(command.RoundingMode)
            || string.IsNullOrWhiteSpace(command.Status)) return Invalid<ChannelOfferView>("reason",
            "Fiyat değişikliği nedeni ve teklif politikası alanları zorunludur.");
        if (ValidatePricing(command.VatInclusion, command.RoundingMode, command.VatRate) is { } pricingError) return pricingError;

        var listPrice = decimal.Round(command.ListPrice, 4, MidpointRounding.ToEven);
        var salePrice = decimal.Round(command.SalePrice, 4, MidpointRounding.ToEven);
        var vatRate = decimal.Round(command.VatRate, 4, MidpointRounding.ToEven);
        var vatInclusion = command.VatInclusion.Trim().ToUpperInvariant();
        var roundingMode = command.RoundingMode.Trim().ToUpperInvariant();
        var safetyStock = decimal.Round(command.SafetyStock, 4, MidpointRounding.ToEven);
        var status = command.Status.Trim();
        var change = ChannelOfferChangePolicy.Classify(offer, listPrice, salePrice, currency, vatRate, vatInclusion, roundingMode, safetyStock, status);
        // The "Özel Fiyat" choice is no part of what is sent: storing it alone (the same prices with a new choice) keeps
        // the offer's version, so a price edit loaded before it is not refused, and queues nothing.
        if (!change.Any)
        {
            if (command.FollowsPanelPrice is { } choice && offer.FollowsPanelPrice != choice)
            {
                offer.FollowsPanelPrice = choice;
                await db.SaveChangesAsync(cancellationToken);
            }
            return ServiceResult<ChannelOfferView>.Ok(Map(offer));
        }
        if (command.FollowsPanelPrice is { } followsPanelPrice) offer.FollowsPanelPrice = followsPanelPrice;
        offer.ListPrice = listPrice;
        offer.SalePrice = salePrice;
        offer.Currency = currency;
        offer.VatRate = vatRate;
        offer.VatInclusion = vatInclusion;
        offer.RoundingMode = roundingMode;
        offer.SafetyStock = safetyStock;
        offer.Status = status;
        offer.BumpVersion();
        // Only a change of the values the outbound price is made of is a new price version: a save that leaves them as they
        // were (a safety stock or status edit, a save without changes) sends no price to any marketplace.
        if (change.Price)
        {
            offer.PriceVersion++;
            db.ChannelPriceHistory.Add(new ChannelPriceHistory
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                OfferId = offer.Id,
                PriceVersion = offer.PriceVersion,
                ListPrice = offer.ListPrice,
                SalePrice = offer.SalePrice,
                Currency = offer.Currency,
                Reason = command.Reason.Trim(),
                ActorSource = $"USER:{userId:D}",
                EffectiveAt = timeProvider.GetUtcNow()
            });
        }
        // The quantity sent is the available stock less the safety stock (1 kept of 3 sends 2), so a new safety stock is a
        // stock change of this offer: its stock mark is cleared and the next send carries the new quantity on every platform.
        if (change.SafetyStock) offer.LastStockProjectionVersion = null;
        // E: the edited price or quantity goes to the offer's connection when its automatic writes are on, committed with the edit.
        if (change.Price || change.SafetyStock || change.Status)
            await StockProjectionOutbox.EnqueuePriceChangesAsync(db, tenantId, [offer], timeProvider.GetUtcNow(), cancellationToken, _ => change.Price);
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<ChannelOfferView>.Ok(Map(offer));
    }

    public async Task<ServiceResult<ChannelOfferPanelFollowView>> SetOfferPanelFollowAsync(Guid tenantId, SetChannelOfferPanelFollowCommand command, CancellationToken cancellationToken)
    {
        var variantIds = (command.VariantIds ?? []).Distinct().ToArray();
        if (variantIds.Length == 0) return Invalid<ChannelOfferPanelFollowView>("variantIds", "En az bir varyant seçilmelidir.");
        if (variantIds.Length > MaxPanelFollowVariants) return Invalid<ChannelOfferPanelFollowView>("variantIds", $"Tek seferde en fazla {MaxPanelFollowVariants} varyant seçilebilir.");
        if (!await db.PlatformConnections.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == command.ConnectionId, cancellationToken))
            return Invalid<ChannelOfferPanelFollowView>("connectionId", "Bağlantı bulunamadı.");
        // Only the choice is stored: prices, versions and the send marks stay as they are, so nothing is queued.
        var offers = await db.ChannelOffers.Where(x => x.TenantId == tenantId && x.ConnectionId == command.ConnectionId && variantIds.Contains(x.VariantId) && x.FollowsPanelPrice != command.FollowsPanelPrice).ToListAsync(cancellationToken);
        foreach (var offer in offers) offer.FollowsPanelPrice = command.FollowsPanelPrice;
        if (offers.Count > 0) await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<ChannelOfferPanelFollowView>.Ok(new(offers.Count));
    }

    private const int MaxPanelFollowVariants = 2000;

    // stockCode (n11) limits the send to one linked variant, which is how the
    // first controlled n11 write is made before the automatic flows are on.
    public async Task<ServiceResult<Guid>> EnqueuePriceInventorySyncAsync(Guid tenantId, Guid connectionId, string idempotencyKey, string correlationId, CancellationToken cancellationToken, string? stockCode = null)
    {
        var connection = await db.PlatformConnections.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId
                && (x.PlatformCode == PlatformCodes.Trendyol && x.Status == "ACTIVE"
                    || (x.PlatformCode == PlatformCodes.N11 || x.PlatformCode == PlatformCodes.Pazarama || x.PlatformCode == PlatformCodes.PttAvm || x.PlatformCode == PlatformCodes.Hepsiburada)
                    && (x.Status == "ACTIVE" || x.Status == "VERIFIED")),
                cancellationToken);
        // Hepsiburada is accepted only for the SIT certification upload of a STAGE connection; any other
        // Hepsiburada connection (PRODUCTION) gets the same refusal as before.
        if (connection is not null && connection.PlatformCode == PlatformCodes.Hepsiburada && !HepsiburadaStageCertificationPolicy.IsStageHepsiburada(connection)) connection = null;
        if (connection is null) return ServiceResult<Guid>.Fail("ACTIVE_CONNECTION_REQUIRED", "Fiyat-stok gönderimi için aktif Trendyol veya aktif/doğrulanmış N11, Pazarama ya da PttAVM bağlantısı gerekir.", 422);
        if (connection.PlatformCode == PlatformCodes.Hepsiburada) return await EnqueueHepsiburadaStagePriceInventoryAsync(tenantId, connection, idempotencyKey, correlationId, stockCode, cancellationToken);
        Guid? variantId = null;
        if (!string.IsNullOrWhiteSpace(stockCode))
        {
            if (connection.PlatformCode is not (PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm)) return ServiceResult<Guid>.Fail("VALIDATION_FAILED",
                "Stok koduyla tekil gönderim yalnız N11, Pazarama ve PttAVM bağlantısında kullanılabilir.", 422);
            var code = stockCode.Trim();
            variantId = connection.PlatformCode == PlatformCodes.PttAvm
                ? await PttAvmSendVariantAsync(tenantId, connectionId, code, cancellationToken)
                : await db.MarketplaceVariantLinks.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ExternalId == code)
                    .Select(x => (Guid?)x.VariantId)
                    .SingleOrDefaultAsync(cancellationToken);
            if (variantId is null && connection.PlatformCode == PlatformCodes.PttAvm) return ServiceResult<Guid>.Fail("PTTAVM_BARCODE_NOT_LINKED", $"'{code}' barkodu panelde bir varyanta bağlı değil. Önce PttAVM ürün eşleştirmesini çalıştırın.",
                422);
            if (variantId is null) return ServiceResult<Guid>
                .Fail(connection.PlatformCode == PlatformCodes.Pazarama ? "PAZARAMA_BARCODE_NOT_LINKED" : "N11_STOCK_CODE_NOT_LINKED",
                    connection.PlatformCode == PlatformCodes.Pazarama
                    ? $"'{code}' barkodu panelde bir varyanta bağlı değil. Önce Pazarama ürün eşleştirmesini çalıştırın."
                    : $"'{code}' stok kodu panelde bir varyanta bağlı değil. Önce N11 ürün eşleştirmesini çalıştırın.", 404);
            if (connection.PlatformCode is not (PlatformCodes.Pazarama or PlatformCodes.PttAvm)
                && !await db.ConnectionSyncPolicies.AsNoTracking()
                    .AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId
                        && x.ResourceType == MarketplaceExternalWritePolicies.Stock && x.Enabled, cancellationToken))
                return ServiceResult<Guid>.Fail("EXTERNAL_WRITE_POLICY_DISABLED", "Stok dış yazma akışı kapalı.", 422);
        }
        if (!IntegrationRuntimePolicy.IsSupportedEnvironment(connection)) return ServiceResult<Guid>.Fail("ENVIRONMENT_INVALID", "Fiyat-stok gönderimi yalnız test ya da canlı mağaza bağlantısında yapılabilir.", 422);
        if (PanelWritesBlocked(connection) is { } blocked) return blocked;
        // A PTT AVM send from the panel also needs the connection's "Manuel Dış Yazmalar" switch (MANUAL_WRITE).
        if (PttAvmManualWritePolicy.Applies(connection.PlatformCode))
        {
            var manualPolicyEnabled = await db.ConnectionSyncPolicies.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == MarketplaceExternalWritePolicies.Manual)
                .Select(x => (bool?)x.Enabled)
                .SingleOrDefaultAsync(cancellationToken);
            if (PttAvmManualWritePolicy.Decide(masterWritesEnabled: true, manualPolicyEnabled) != PttAvmManualWriteDecision.Allowed)
                return ServiceResult<Guid>.Fail(PttAvmManualWritePolicy.DisabledCode, PttAvmManualWritePolicy.DisabledMessage, 422);
        }
        var pricePolicy = await db.ConnectionSyncPolicies.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == MarketplaceExternalWritePolicies.Price, cancellationToken);
        // Pazarama and PTT AVM sends started from the panel are manual: the connection switch is the only gate; the
        // automatic price/stock policies only govern sends the system starts on its own.
        var manual = connection.PlatformCode is PlatformCodes.Pazarama or PlatformCodes.PttAvm;
        if (!manual && pricePolicy is not null && !pricePolicy.Enabled) return ServiceResult<Guid>.Fail("EXTERNAL_WRITE_POLICY_DISABLED", "Fiyat dış yazma akışı kapalı.", 422);
        // The request writes stock as well (Trendyol's too), so the stock policy must allow it.
        if (!manual && !await StockWritePolicyAllowsAsync(tenantId, connectionId, cancellationToken)) return ServiceResult<Guid>.Fail("EXTERNAL_WRITE_POLICY_DISABLED", "Stok dış yazma akışı kapalı.", 422);
        var build = await new PriceInventoryComposer(db).BuildAsync(tenantId, connectionId, new() { VariantId = variantId }, cancellationToken);
        if (!build.Succeeded) return ServiceResult<Guid>.Fail(build.Error!.Code, build.Error.Message, build.Error.Status, build.Error.FieldErrors);
        var draft = build.Value!; var dedup = PriceInventoryOutboxPolicy.DedupKey(connectionId, draft.Lines);
        var id = Guid.CreateVersion7(); var now = timeProvider.GetUtcNow();
        var payload = JsonSerializer.Serialize(new PriceInventoryJobPayload(id, connectionId, "SUBMIT", draft.PayloadHash, draft.PayloadJson, draft.Lines, null, null, variantId, null, manual, Trigger: PriceStockSendTriggers.PanelSend));
        var writeDelay = pricePolicy is null || manual ? 0 : Math.Clamp(pricePolicy.IntervalSeconds, 0, 86_400);
        var enqueued = await Jobs.JobEnqueuer.EnqueueAsync(db,
            new IntegrationJobRequest(tenantId, connectionId, MarketplaceJobTypes.PriceInventorySync, payload, dedup, correlationId,
                now.AddSeconds(writeDelay))
            {
                Id = id,
                EffectIdempotencyKey = $"{dedup}:{Hash(idempotencyKey.Trim())}",
                Priority = JobPriorityPolicy.ForUser(MarketplaceJobTypes.PriceInventorySync),
                TriggerType = "user",
                MaxAttempts = 10,
                CreatedAt = now
            },
            JobDedupPolicy.ReuseHeldElseRetire, cancellationToken);
        if (!enqueued.Created) return ServiceResult<Guid>.Ok(enqueued.JobId);
        await db.SaveChangesAsync(cancellationToken); return ServiceResult<Guid>.Ok(id);
    }

    // A PTT AVM send names a variant by its code (stock code or barcode) or a product by its PTT AVM barcode (the model
    // code); the composer sends the whole product either way, so any linked variant of the product will do.
    private async Task<Guid?> PttAvmSendVariantAsync(Guid tenantId, Guid connectionId, string code, CancellationToken cancellationToken) =>
        await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && (x.ExternalId == code || x.ExternalBarcode == code || x.ExternalSku == code))
            .OrderBy(x => x.Id)
            .Select(x => (Guid?)x.VariantId)
            .FirstOrDefaultAsync(cancellationToken)
        ?? await (from productLink in db.MarketplaceProductLinks.AsNoTracking()
                  join variant in db.ProductVariants.AsNoTracking() on new { productLink.TenantId, productLink.ProductId } equals new { variant.TenantId, variant.ProductId }
                  join variantLink in db.MarketplaceVariantLinks.AsNoTracking() on new { variant.TenantId, VariantId = variant.Id, productLink.ConnectionId } equals new { variantLink.TenantId, variantLink.VariantId, variantLink.ConnectionId }
                  where productLink.TenantId == tenantId && productLink.ConnectionId == connectionId && productLink.ExternalCode == code
                  orderby variant.SortOrder, variant.Id
                  select (Guid?)variant.Id)
            .FirstOrDefaultAsync(cancellationToken);

    // Hepsiburada SIT certification: an upload of the imported SIT offers, started from the panel on a STAGE
    // connection. It is a manual operation, so the automatic price/stock policies do not apply, but it meets the
    // same external-write gate as every send the owner starts (the server's switch and the connection's own;
    // owner decision, 10 Dec 2026). The worker sends it as a manual operation and the adapter still
    // requires an operational STAGE connection with PRICE_WRITE/INVENTORY_WRITE evidence. Each click (a new
    // Idempotency-Key) makes a new upload, so a fresh inventoryUploadId can always be produced.
    private async Task<ServiceResult<Guid>> EnqueueHepsiburadaStagePriceInventoryAsync(Guid tenantId, PlatformConnection connection, string idempotencyKey, string correlationId, string? stockCode, CancellationToken cancellationToken)
    {
        if (!IntegrationRuntimePolicy.IsOperationalStage(connection)) return ServiceResult<Guid>
            .Fail("STAGE_CONNECTION_NOT_READY",
                "Test fiyat-stok yüklemesi için bağlantı etkin olmalı ve son bağlantı testi hatasız bitmeli; önce bağlantıyı test edin.", 422);
        if (PanelWritesBlocked(connection) is { } blocked) return blocked;
        if (!string.Equals(configuration["Hepsiburada:AuthenticationMode"], "BASIC", StringComparison.OrdinalIgnoreCase)) return ServiceResult<Guid>
            .Fail("HEPSIBURADA_AUTHENTICATION_UNVERIFIED", "Hepsiburada giriş bilgileri test hesabında doğrulanana kadar fiyat-stok gönderilemez.",
                422);
        Guid? variantId = null;
        if (!string.IsNullOrWhiteSpace(stockCode))
        {
            var code = stockCode.Trim();
            var variantIds = await db.MarketplaceVariantLinks.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connection.Id && x.ExternalId == code)
                .Select(x => x.VariantId)
                .ToListAsync(cancellationToken);
            if (variantIds.Count != 1) return ServiceResult<Guid>.Fail("HEPSIBURADA_SKU_NOT_LINKED", $"'{code}' Hepsiburada ürün kodu panelde tek bir varyanta bağlı değil. Önce Hepsiburada ürün eşleştirmesini çalıştırın.", 404);
            variantId = variantIds[0];
        }
        var build = await new PriceInventoryComposer(db).BuildHepsiburadaStageAsync(tenantId, connection.Id, cancellationToken, variantId);
        if (!build.Succeeded) return ServiceResult<Guid>.Fail(build.Error!.Code, build.Error.Message, build.Error.Status, build.Error.FieldErrors);
        var draft = build.Value!;
        var key = idempotencyKey.Trim();
        var dedup = $"{PriceInventoryOutboxPolicy.DedupKey(connection.Id, draft.Lines)}:sit:{Hash(key)[..32]}";
        var id = Guid.CreateVersion7(); var now = timeProvider.GetUtcNow();
        var payload = JsonSerializer.Serialize(new PriceInventoryJobPayload(id, connection.Id, "SUBMIT", draft.PayloadHash, draft.PayloadJson, draft.Lines, null, null, variantId, null, Manual: true, Trigger: PriceStockSendTriggers.PanelSend));
        // Each click is its own upload (the key carries the Idempotency-Key): the same click again is that job, whatever its state.
        var enqueued = await Jobs.JobEnqueuer.EnqueueAsync(db,
            new IntegrationJobRequest(tenantId, connection.Id, MarketplaceJobTypes.PriceInventorySync, payload, dedup, correlationId, now)
            {
                Id = id,
                EffectIdempotencyKey = $"{dedup}:{Hash(key)}",
                Priority = JobPriorityPolicy.ForUser(MarketplaceJobTypes.PriceInventorySync),
                TriggerType = "user",
                MaxAttempts = 10,
                CreatedAt = now
            },
            JobDedupPolicy.ReuseAnyWithKey, cancellationToken);
        if (!enqueued.Created) return ServiceResult<Guid>.Ok(enqueued.JobId);
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<Guid>.Ok(id);
    }

    // price/stock: what "Platformlarda Güncelle" picked; both by default. The part not picked is held (left out of the
    // request, not recorded as sent). Manual: only the general external-write gate applies, whatever was picked.
    public async Task<ServiceResult<Guid>> EnqueueProductPriceInventorySyncAsync(Guid tenantId, Guid productId, Guid connectionId, string idempotencyKey, string correlationId, CancellationToken cancellationToken, bool price = true, bool stock = true)
    {
        if (!price && !stock) return ServiceResult<Guid>.Fail("PRICE_INVENTORY_FIELDS_REQUIRED", "Fiyat veya stoktan en az biri seçilmelidir.", 422);
        // A draft is never sent to a marketplace (ProductDraftPolicy).
        if (await EffectiveCatalog.Products(db).AnyAsync(x => x.TenantId == tenantId && x.Id == productId && x.Status == ProductStatus.Draft, cancellationToken))
            return ServiceResult<Guid>.Fail(ProductDraftPolicy.SendBlockedCode, ProductDraftPolicy.SendBlockedMessage, 422);
        if (await db.PlatformConnections.AsNoTracking()
            .AnyAsync(x => x.TenantId == tenantId && x.Id == connectionId && x.PlatformCode == PlatformCodes.PttAvm,
                cancellationToken)) return await EnqueuePttAvmProductPriceInventoryAsync(tenantId,
            productId, connectionId, idempotencyKey, correlationId, price, stock, cancellationToken);
        var connection = await db.PlatformConnections.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId
                && ((x.PlatformCode == PlatformCodes.Trendyol || x.PlatformCode == PlatformCodes.Hepsiburada || x.PlatformCode == PlatformCodes.N11) && x.Status == "ACTIVE"
                    || x.PlatformCode == PlatformCodes.Pazarama && (x.Status == "ACTIVE" || x.Status == "VERIFIED")),
                cancellationToken);
        // A send the owner starts on a product is manual on every marketplace (PanelPriceStockSendPolicy): the general
        // external-write gate decides, the automatic price/stock policies (PRICE_WRITE, STOCK_WRITE) do not, and the job
        // carries Manual so the worker asks none of them either. Pazarama builds its price and stock together.
        var refusal = connection is null
            ? ServiceResult<Guid>.Fail("ACTIVE_CONNECTION_REQUIRED", "Ürüne özel fiyat-stok gönderimi için ACTIVE Trendyol, Hepsiburada veya N11 ya da aktif/doğrulanmış Pazarama bağlantısı gerekir.", 422)
            : !IntegrationRuntimePolicy.IsSupportedEnvironment(connection)
                ? ServiceResult<Guid>.Fail("ENVIRONMENT_INVALID", "Fiyat-stok gönderimi yalnız test ya da canlı mağaza bağlantısında yapılabilir.", 422)
                : PanelWritesBlocked(connection);
        await ShadowPanelSend(tenantId, connectionId, refusal is null, cancellationToken);
        // Write gates, plan item 6: with MarketplaceSync:WriteGates:PanelSend:UseWritePermission set (default off, not measured yet)
        // WritePermission's PanelSendService stage must also pass; a refusal keeps the code and text above.
        var verdict = await WriteGateDecision.DecideByIdAsync(db, configuration, WriteGateFamily.PanelSend, "InventoryService.EnqueueProductPriceInventorySyncAsync", WriteGateStage.PanelSendService,
            tenantId, connectionId, refusal is null, cancellationToken);
        if (!verdict.Allowed || connection is null)
            return refusal ?? ServiceResult<Guid>.Fail(PanelPriceStockSendPolicy.BlockedCode, PanelPriceStockSendPolicy.Message(PanelPriceStockSendDecision.ConnectionWritesOff, connection?.DisplayName ?? ""), 422);
        stock = PriceStockParts.Stock(connection.PlatformCode, price, stock);
        var build = await new PriceInventoryComposer(db).BuildAsync(tenantId, connectionId, new() { ProductId = productId, HoldPrice = !price, HoldStock = !stock }, cancellationToken);
        if (!build.Succeeded) return ServiceResult<Guid>.Fail(build.Error!.Code, build.Error.Message, build.Error.Status, build.Error.FieldErrors);
        var draft = build.Value!;
        // A send of one part is a job of its own: a standing full send of the same values must not answer for it, nor the other way round.
        var dedup = PriceInventoryOutboxPolicy.DedupKey(connectionId, draft.Lines) + (price && stock ? "" : price ? ":price" : ":stock");
        var id = Guid.CreateVersion7();
        var now = timeProvider.GetUtcNow();
        var payload = JsonSerializer.Serialize(new PriceInventoryJobPayload(id, connectionId, "SUBMIT", draft.PayloadHash, draft.PayloadJson,
            draft.Lines, null, null, null, productId, Manual: true, Trigger: PriceStockSendTriggers.PanelSend, HoldPrice: !price, HoldStock: !stock));
        var enqueued = await Jobs.JobEnqueuer.EnqueueAsync(db,
            new IntegrationJobRequest(tenantId, connectionId, MarketplaceJobTypes.PriceInventorySync, payload, dedup, correlationId, now)
            {
                Id = id,
                EffectIdempotencyKey = $"{dedup}:{Hash(idempotencyKey.Trim())}",
                Priority = JobPriorityPolicy.ForUser(MarketplaceJobTypes.PriceInventorySync),
                TriggerType = "user",
                MaxAttempts = 10,
                CreatedAt = now
            },
            JobDedupPolicy.ReuseHeldElseRetire, cancellationToken);
        if (!enqueued.Created) return ServiceResult<Guid>.Ok(enqueued.JobId);
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<Guid>.Ok(id);
    }

    // A missing policy row means the flow was never switched off, the same rule the worker applies.
    private async Task<bool> StockWritePolicyAllowsAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var policy = await db.ConnectionSyncPolicies.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == MarketplaceExternalWritePolicies.Stock, cancellationToken);
        return policy is null || policy.Enabled;
    }

    // An offer kept without VAT is grossed up with its own rate when it is sent, so the VAT mode and
    // the rounding mode must be ones the outbound price rule knows.
    private static ServiceResult<ChannelOfferView>? ValidatePricing(string vatInclusion, string roundingMode, decimal vatRate)
    {
        if (!ChannelOfferPricePolicy.IsKnownVatInclusion(vatInclusion)) return Invalid<ChannelOfferView>("vatInclusion", "KDV durumu INCLUDED veya EXCLUDED olmalıdır.");
        if (!ChannelOfferPricePolicy.IsKnownRoundingMode(roundingMode)) return Invalid<ChannelOfferView>("roundingMode", "Yuvarlama modu HALF_EVEN, HALF_UP, UP, DOWN, CEILING veya FLOOR olmalıdır.");
        if (ChannelOfferPricePolicy.IsVatExcluded(vatInclusion) && vatRate > 100) return Invalid<ChannelOfferView>("vatRate", "KDV hariç fiyat için KDV oranı 0-100 arasında olmalıdır.");
        return null;
    }

    // Write gates, plan item 6 phase F1: the gate decision of a product's "Platformlarda Güncelle" send (what this service checks
    // before it builds the request), compared with WritePermission's PanelSendService stage (WriteGateShadow). Decides nothing.
    private Task ShadowPanelSend(Guid tenantId, Guid connectionId, bool allowed, CancellationToken cancellationToken) =>
        WriteGateShadow.Current.CompareAsync(db, configuration, "InventoryService.EnqueueProductPriceInventorySyncAsync", tenantId, connectionId, allowed, cancellationToken, WriteGateStage.PanelSendService);

    // The general external-write gate of a send the owner starts, with a message naming the switch that blocks.
    private ServiceResult<Guid>? PanelWritesBlocked(PlatformConnection connection)
    {
        var decision = PanelPriceStockSendPolicy.Decide(configuration.GetValue<bool>("FeatureFlags:ExternalWrites"), StockProjectionOutbox.StoredExternalWritesEnabled(connection.SettingsJson));
        return decision == PanelPriceStockSendDecision.Allowed ? null : ServiceResult<Guid>.Fail(PanelPriceStockSendPolicy.BlockedCode, PanelPriceStockSendPolicy.Message(decision, connection.DisplayName), 422);
    }
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private async Task<InventoryItemView?> FindItemAsync(Guid tenantId, Guid itemId, CancellationToken cancellationToken) =>
        await (from item in db.InventoryItems.AsNoTracking()
               join variant in db.ProductVariants.AsNoTracking() on new { item.TenantId, Id = item.VariantId } equals new { variant.TenantId, variant.Id }
               where item.TenantId == tenantId && item.Id == itemId
               select Map(item, variant.Sku)).SingleOrDefaultAsync(cancellationToken);

    private Guid Decode(string? cursor) => cursors.TryDecode(cursor, out var id) ? id : throw new ArgumentException("Cursor geçersiz veya süresi dolmuş.", nameof(cursor));
    private PageResult<T> Page<T>(List<T> rows, int limit, Func<T, Guid> id) { var hasMore = rows.Count > limit; var items = rows.Take(limit).ToList(); return new(items, hasMore ? cursors.Encode(id(items[^1])) : null, hasMore); }
    private static InventoryItemView Map(InventoryItem value, string sku) =>
        new(value.Id, value.VariantId, sku, value.LocationCode, value.OnHand, value.Reserved, value.Available, value.ProjectionVersion,
            value.ReconciledAt, value.Version, value.ObservedRemoteQuantity, value.ObservedRemoteAt);
    private static ChannelOfferView Map(ChannelOffer value) =>
        new(value.Id, value.ConnectionId, value.VariantId, value.ListPrice, value.SalePrice, value.Currency, value.VatRate, value.VatInclusion,
            value.RoundingMode, value.SafetyStock, value.Status, value.PriceVersion, value.Version, value.FollowsPanelPrice);
    private static ServiceResult<T> Invalid<T>(string field, string message) => ServiceResult<T>.Fail("VALIDATION_FAILED", message, 422, new Dictionary<string, string[]> { [field] = [message] });
    private static ServiceResult<T> NotFound<T>() => ServiceResult<T>.Fail("RESOURCE_NOT_FOUND", "Kayıt bulunamadı.", 404);
    private static ServiceResult<T> Conflict<T>(string code, string message) => ServiceResult<T>.Fail(code, message, 409);
}
