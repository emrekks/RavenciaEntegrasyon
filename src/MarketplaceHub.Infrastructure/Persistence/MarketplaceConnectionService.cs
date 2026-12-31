using System.Text.Json;
using System.Text.Json.Serialization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Contracts;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed class MarketplaceConnectionService(AppDbContext db, CursorCodec cursors, IDataProtectionProvider dataProtection,
    TokenHasher tokenHasher, TimeProvider timeProvider, IConfiguration configuration, IInstantNotificationService? instantNotifications = null, ReportCache? reports = null)
    : IMarketplaceConnectionService
{
    internal const int InitialDataSyncPriority = -1;
    private static readonly string[] TrendyolCapabilityCodes =
    [
        MarketplaceCapabilities.ConnectionTest, MarketplaceCapabilities.ReferenceRead, MarketplaceCapabilities.ProductRead, MarketplaceCapabilities.ProductWrite,
        MarketplaceCapabilities.InventoryWrite, MarketplaceCapabilities.PriceWrite, MarketplaceCapabilities.OrderRead, MarketplaceCapabilities.OrderWebhook,
        MarketplaceCapabilities.ShipmentWrite, MarketplaceCapabilities.LabelRead, MarketplaceCapabilities.LabelWrite, MarketplaceCapabilities.ReturnRead, MarketplaceCapabilities.ReturnWrite,
        InvoicingCapabilities.InvoiceDeliver
    ];
    private static readonly string[] EfaturamCapabilityCodes =
    [
        InvoicingCapabilities.ConnectionTest, InvoicingCapabilities.InvoiceSubmit,
        InvoicingCapabilities.InvoiceStatusRead, InvoicingCapabilities.InvoiceDocumentRead, InvoicingCapabilities.InvoiceCancel
    ];
    private static readonly string[] ShopifyCapabilityCodes =
    [
        MarketplaceCapabilities.ConnectionTest, MarketplaceCapabilities.ReferenceRead, MarketplaceCapabilities.ProductRead,
        MarketplaceCapabilities.ProductWrite, MarketplaceCapabilities.PublicationRead, MarketplaceCapabilities.PublicationWrite,
        MarketplaceCapabilities.OrderRead, MarketplaceCapabilities.PriceWrite, MarketplaceCapabilities.InventoryWrite,
        MarketplaceCapabilities.ShipmentWrite, MarketplaceCapabilities.LabelWrite, MarketplaceCapabilities.ReturnRead,
        MarketplaceCapabilities.ReturnWrite, InvoicingCapabilities.InvoiceDeliver
    ];
    internal static readonly string[] HepsiburadaCapabilityCodes =
    [
        MarketplaceCapabilities.ConnectionTest, MarketplaceCapabilities.ReferenceRead, MarketplaceCapabilities.ProductRead,
        MarketplaceCapabilities.ProductWrite, MarketplaceCapabilities.InventoryWrite, MarketplaceCapabilities.PriceWrite,
        MarketplaceCapabilities.OrderRead, MarketplaceCapabilities.ShipmentWrite, MarketplaceCapabilities.LabelRead,
        MarketplaceCapabilities.LabelWrite, MarketplaceCapabilities.ReturnRead, MarketplaceCapabilities.ReturnWrite,
        InvoicingCapabilities.InvoiceDeliver
    ];
    // n11 has no sandbox; every capability starts UNKNOWN and is proven on the
    // live store (reads by the connection test, writes by a controlled first write).
    internal static readonly string[] N11CapabilityCodes =
    [
        MarketplaceCapabilities.ConnectionTest, MarketplaceCapabilities.ReferenceRead, MarketplaceCapabilities.ProductRead,
        MarketplaceCapabilities.ProductWrite, MarketplaceCapabilities.PublicationRead, MarketplaceCapabilities.PublicationWrite,
        MarketplaceCapabilities.InventoryWrite, MarketplaceCapabilities.PriceWrite, MarketplaceCapabilities.OrderRead,
        MarketplaceCapabilities.ShipmentWrite, MarketplaceCapabilities.ReturnRead, MarketplaceCapabilities.ReturnWrite,
        MarketplaceCapabilities.QuestionRead, MarketplaceCapabilities.QuestionWrite, InvoicingCapabilities.InvoiceDeliver
    ];
    // Pazarama documents no sandbox either: the same capabilities start UNKNOWN and are proven
    // on the live store (reads by the connection test, writes by a controlled first write).
    internal static readonly string[] PazaramaCapabilityCodes =
    [
        MarketplaceCapabilities.ConnectionTest, MarketplaceCapabilities.ReferenceRead, MarketplaceCapabilities.ProductRead,
        MarketplaceCapabilities.ProductWrite, MarketplaceCapabilities.PublicationRead, MarketplaceCapabilities.PublicationWrite,
        MarketplaceCapabilities.InventoryWrite, MarketplaceCapabilities.PriceWrite, MarketplaceCapabilities.OrderRead,
        MarketplaceCapabilities.ShipmentWrite, MarketplaceCapabilities.ReturnRead, MarketplaceCapabilities.ReturnWrite,
        MarketplaceCapabilities.QuestionRead, MarketplaceCapabilities.QuestionWrite, InvoicingCapabilities.InvoiceDeliver
    ];
    // PTT AVM has no sandbox either. Phase 1 carries only the capabilities its connection test
    // reads; the later phases add their codes (docs/PTTAVM-ENTEGRASYON-PLANI.md §6).
    internal static readonly string[] PttAvmCapabilityCodes =
    [
        MarketplaceCapabilities.ConnectionTest, MarketplaceCapabilities.OrderRead, MarketplaceCapabilities.ProductRead,
        MarketplaceCapabilities.ReferenceRead, MarketplaceCapabilities.PriceWrite, MarketplaceCapabilities.InventoryWrite,
        MarketplaceCapabilities.ProductWrite, MarketplaceCapabilities.PublicationRead, MarketplaceCapabilities.PublicationWrite
    ];
    private readonly IDataProtector _webhookProtector = dataProtection.CreateProtector("MarketplaceHub.WebhookVerifier.v1");
    private readonly ConnectionViews views = new(db, cursors, timeProvider, configuration);
    private readonly ConnectionSyncPolicies syncPolicies = new(db, timeProvider, configuration);
    private readonly ActivationBootstrap activation = new(db, timeProvider, configuration);
    private readonly ConnectionCredentialWrites credentials = new(db, dataProtection, timeProvider, new ConnectionViews(db, cursors, timeProvider, configuration));

    public Task<ServiceResult<ConnectionView>> CreateAsync(Guid tenantId, CreateConnectionCommand command, CancellationToken cancellationToken) =>
        credentials.CreateAsync(tenantId, command, cancellationToken);

    public Task<ServiceResult<ConnectionView>> RotateCredentialAsync(Guid tenantId, Guid id, long expectedVersion, CredentialCommand command, CancellationToken cancellationToken) =>
        credentials.RotateCredentialAsync(tenantId, id, expectedVersion, command, cancellationToken);

    public Task<ServiceResult<IReadOnlyList<SyncPolicyView>>> SyncPoliciesAsync(Guid tenantId, Guid id, CancellationToken cancellationToken) =>
        syncPolicies.SyncPoliciesAsync(tenantId, id, cancellationToken);

    public Task<ServiceResult<SyncPolicyView>> UpsertSyncPolicyAsync(Guid tenantId, Guid id, string resourceType, long? expectedVersion,
        UpdateSyncPolicyCommand command, CancellationToken cancellationToken, bool elevated = true, Guid? actorUserId = null) =>
        syncPolicies.UpsertSyncPolicyAsync(tenantId, id, resourceType, expectedVersion, command, cancellationToken, elevated, actorUserId);

    public Task<ServiceResult<IReadOnlyList<SyncPolicyView>>> UpdateExternalWriteGroupAsync(Guid tenantId, Guid id, UpdateExternalWriteGroupCommand command, CancellationToken cancellationToken, bool elevated = true, Guid? actorUserId = null) =>
        syncPolicies.UpdateExternalWriteGroupAsync(tenantId, id, command, cancellationToken, elevated, actorUserId);

    public Task<PageResult<ConnectionView>> ListAsync(Guid tenantId, int limit, string? after, CancellationToken cancellationToken) =>
        views.ListAsync(tenantId, limit, after, cancellationToken);

    public async Task<ServiceResult<ConnectionView>> GetAsync(Guid tenantId, Guid id, CancellationToken cancellationToken)
    {
        var connection = await Find(tenantId, id, cancellationToken);
        if (connection is null) return NotFound<ConnectionView>();
        var errorTimes = await views.LastErrorTimesAsync(tenantId, [connection], cancellationToken);
        return ServiceResult<ConnectionView>.Ok(views.Map(connection, await HasCredential(tenantId, id, cancellationToken)) with { LastErrorAt = errorTimes.GetValueOrDefault(id) });
    }

    public async Task<ServiceResult<ConnectionView>> UpdateAsync(Guid tenantId, Guid id, long expectedVersion, UpdateConnectionCommand command, CancellationToken cancellationToken, bool elevated = true)
    {
        var connection = await db.PlatformConnections.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id && x.Status != "DELETED"
            && (x.PlatformCode == PlatformCodes.Trendyol || x.PlatformCode == "TRENDYOL_EFATURAM" || x.PlatformCode == PlatformCodes.Shopify
                || x.PlatformCode == PlatformCodes.Hepsiburada || x.PlatformCode == PlatformCodes.N11 || x.PlatformCode == PlatformCodes.Pazarama || x.PlatformCode == PlatformCodes.PttAvm),
            cancellationToken);
        if (connection is null) return NotFound<ConnectionView>();
        if (!ActiveIntegrationScope.Contains(connection.PlatformCode)) return Deferred<ConnectionView>();
        if (connection.Version != expectedVersion) return Precondition<ConnectionView>(connection.Version);
        if (string.IsNullOrWhiteSpace(command.DisplayName)) return Invalid<ConnectionView>("connection", "Bağlantı adı zorunludur.");
        if (MarketplaceInvoiceCreationPolicy.UpdateRefusal(connection.PlatformCode, command.InvoiceCreationEnabled) is { } invoiceRefusal)
            return Invalid<ConnectionView>("invoiceCreationEnabled", invoiceRefusal);
        if (MarketplaceInvoiceTrackingPolicy.UpdateRefusal(connection.PlatformCode, command.InvoiceTrackingEnabled,
                command.InvoiceCreationEnabled ?? MarketplaceInvoiceCreationPolicy.IsEnabled(connection.PlatformCode, connection.SettingsJson)) is { } trackingRefusal)
            return Invalid<ConnectionView>("invoiceTrackingEnabled", trackingRefusal);
        if ((command.N11ShipmentTemplate is not null || command.N11PreparingDay.HasValue) && connection.PlatformCode != PlatformCodes.N11)
            return Invalid<ConnectionView>("n11ShipmentTemplate", "Kargo şablonu ve hazırlık süresi yalnız N11 bağlantısında kullanılır.");
        if (command.N11ShipmentTemplate is not null && command.N11ShipmentTemplate.Trim().Length > N11ProductPublicationComposer.MaxShipmentTemplateLength)
            return Invalid<ConnectionView>("n11ShipmentTemplate", $"N11 kargo şablonu adı en fazla {N11ProductPublicationComposer.MaxShipmentTemplateLength} karakter olabilir.");
        if (command.N11PreparingDay is < 1 or > N11ProductPublicationComposer.MaxPreparingDay)
            return Invalid<ConnectionView>("n11PreparingDay", $"N11 hazırlık süresi 1-{N11ProductPublicationComposer.MaxPreparingDay} gün arasında olmalıdır.");

        var requestedEnvironment = command.Environment?.Trim().ToUpperInvariant();
        if (requestedEnvironment is not null && requestedEnvironment is not ("STAGE" or "PRODUCTION")) return Invalid<ConnectionView>("environment", "Ortam STAGE veya PRODUCTION olmalıdır.");
        if (connection.PlatformCode == PlatformCodes.Shopify && requestedEnvironment == "STAGE") return Invalid<ConnectionView>("environment", "Shopify bağlantısı yalnız Canlı ortamda çalışır.");
        if (connection.PlatformCode == PlatformCodes.N11 && requestedEnvironment == "STAGE") return Invalid<ConnectionView>("environment", "N11 bağlantısı yalnız Canlı ortamda çalışır.");
        if (connection.PlatformCode == PlatformCodes.Pazarama && requestedEnvironment == "STAGE") return Invalid<ConnectionView>("environment", "Pazarama bağlantısı yalnız Canlı ortamda çalışır.");
        if (connection.PlatformCode == PlatformCodes.PttAvm && requestedEnvironment == "STAGE") return Invalid<ConnectionView>("environment", "PttAVM bağlantısı yalnız Canlı ortamda çalışır.");
        if (connection.PlatformCode is PlatformCodes.Shopify or PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm) requestedEnvironment = "PRODUCTION";
        if (command.ExternalStoreId is not null && string.IsNullOrWhiteSpace(command.ExternalStoreId)) return Invalid<ConnectionView>("externalStoreId", "Mağaza/firma kapsamı boş olamaz.");

        var requestedStoreId = connection.PlatformCode == PlatformCodes.Shopify && command.ExternalStoreId is not null
            ? NormalizeShopifyStore(command.ExternalStoreId)
            : command.ExternalStoreId?.Trim();
        if (connection.PlatformCode == PlatformCodes.Shopify && command.ExternalStoreId is not null && requestedStoreId is null) return Invalid<ConnectionView>("externalStoreId",
            "Shopify mağaza adı kısa ad veya myshopify.com adresi olarak girilmelidir.");
        if (connection.PlatformCode == PlatformCodes.PttAvm && command.ExternalStoreId is not null)
        {
            requestedStoreId = PttAvmStoreId(command.ExternalStoreId);
            if (requestedStoreId is null) return Invalid<ConnectionView>("externalStoreId", PttAvmStoreIdMessage);
        }
        // A connection keeps the environment and store it was created for (30 Oct 2026 owner decision): another one is a
        // new connection, so the old store's orders, products and invoices never mix with the new one's.
        if (requestedEnvironment is not null && !string.Equals(connection.Environment, requestedEnvironment, StringComparison.OrdinalIgnoreCase))
            return ScopeImmutable("environment");
        // A new store that never passed a test read and sent nothing, so a mistyped number is corrected in place.
        var correctsStoreId = requestedStoreId is not null && !string.Equals(connection.ExternalStoreId, requestedStoreId, StringComparison.Ordinal);
        if (correctsStoreId && !await NeverConnectedAsync(connection, cancellationToken)) return ScopeImmutable("externalStoreId");
        if (correctsStoreId && connection.PlatformCode == PlatformCodes.Trendyol && !requestedStoreId!.All(char.IsAsciiDigit))
            return Invalid<ConnectionView>("externalStoreId", "Trendyol Satıcı ID yalnız rakamlardan oluşur.");
        if (correctsStoreId && await db.PlatformConnections.AnyAsync(x => x.TenantId == tenantId && x.Id != id && x.Status != ConnectionStatus.Deleted && x.PlatformCode == connection.PlatformCode
                && x.Environment == connection.Environment && x.ExternalStoreId == requestedStoreId, cancellationToken))
            return ServiceResult<ConnectionView>.Fail("CONNECTION_ALREADY_EXISTS", "Bu mağaza için bağlantı zaten var.", 409);
        var invoiceCreationEnabled = MarketplaceInvoiceCreationPolicy.IsEnabled(connection.PlatformCode, connection.SettingsJson);
        var currentSettings = connection.PlatformCode == PlatformCodes.Trendyol ? ReadSettings(connection) : null;
        var hepsiburadaSettings = connection.PlatformCode == PlatformCodes.Hepsiburada ? ReadHepsiburadaSettings(connection) : null;
        var shopifySettings = connection.PlatformCode == PlatformCodes.Shopify ? ReadShopifySettings(connection) : null;
        var efaturamSettings = connection.PlatformCode == "TRENDYOL_EFATURAM" ? ReadEfaturamSettings(connection) : null;
        var n11Settings = connection.PlatformCode == PlatformCodes.N11 ? ReadN11Settings(connection) : null;
        var pazaramaSettings = connection.PlatformCode == PlatformCodes.Pazarama ? ReadPazaramaSettings(connection) : null;
        var pttAvmSettings = connection.PlatformCode == PlatformCodes.PttAvm ? ReadPttAvmSettings(connection) : null;
        var currentExternalWrites = currentSettings?.ExternalWritesEnabled ?? hepsiburadaSettings?.ExternalWritesEnabled
            ?? shopifySettings?.ExternalWritesEnabled ?? efaturamSettings?.ExternalWritesEnabled ?? n11Settings?.ExternalWritesEnabled
            ?? pazaramaSettings?.ExternalWritesEnabled ?? pttAvmSettings?.ExternalWritesEnabled ?? false;
        var invoiceTracked = MarketplaceInvoiceTrackingPolicy.IsTracked(connection.PlatformCode, connection.SettingsJson);
        if (!elevated && ConnectionSettingsChangePolicy.TouchesProtectedSettings(command, currentExternalWrites, invoiceCreationEnabled, invoiceTracked))
            return ServiceResult<ConnectionView>.Fail("PERMISSION_DENIED", "Dış yazma, fatura oluşturma ve fatura takibi ayarlarını yalnız sahip veya yönetici değiştirebilir.", 403);
        var externalWritesRequested = (command.ExternalWritesEnabled ?? currentExternalWrites)
            && (currentSettings is not null || hepsiburadaSettings is not null || shopifySettings is not null || efaturamSettings is not null || n11Settings is not null || pazaramaSettings is not null || pttAvmSettings is not null);
        if (command.ExternalWritesEnabled == true && !configuration.GetValue<bool>("FeatureFlags:ExternalWrites"))
            return ServiceResult<ConnectionView>.Fail("EXTERNAL_WRITES_DISABLED", "Global dış yazma anahtarı kapalı olduğu için dış yazma açılamaz.", 422);
        // A save that does not name the switch leaves it as the store has it, with the global switch off too: nothing is sent
        // while the global one is off, and it opens again as the owner left it.
        var requestedExternalWrites = externalWritesRequested;
        if ((connection.PlatformCode is PlatformCodes.Trendyol or PlatformCodes.Hepsiburada or PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm) && requestedExternalWrites && !currentExternalWrites)
        {
            if (!await HasCredential(tenantId, id, cancellationToken))
                return ServiceResult<ConnectionView>.Fail("CREDENTIAL_REQUIRED", "Dış yazmayı açmadan önce aktif pazar yeri kimlik bilgisi kaydedilmelidir.", 422);
            var connectionTest = await db.PlatformCapabilities.AsNoTracking()
                .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == id && x.Code == MarketplaceCapabilities.ConnectionTest
                    && x.Environment == connection.Environment && x.StoreScope == connection.ExternalStoreId, cancellationToken);
            if (connection.LastSuccessAt is null || connectionTest?.SupportLevel != CapabilitySupportLevel.Supported)
                return ServiceResult<ConnectionView>.Fail("CONNECTION_TEST_REQUIRED", "Dış yazmayı açmadan önce başarılı bağlantı testi ve destek kanıtı gerekir.", 422);
        }
        if (connection.PlatformCode == "TRENDYOL_EFATURAM" && requestedExternalWrites && !currentExternalWrites)
        {
            if (!await HasCredential(tenantId, id, cancellationToken))
                return ServiceResult<ConnectionView>.Fail("CREDENTIAL_REQUIRED", "Dış yazmayı açmadan önce E-Faturam kimlik bilgisi kaydedilmelidir.", 422);
            if (connection.LastSuccessAt is null || !IntegrationRuntimePolicy.IsActive(connection))
                return ServiceResult<ConnectionView>.Fail("CONNECTION_TEST_REQUIRED", "Dış yazmayı açmadan önce başarılı bağlantı testi gerekir.", 422);
        }
        if (connection.PlatformCode == PlatformCodes.Shopify && requestedExternalWrites && !currentExternalWrites)
        {
            if (!await HasCredential(tenantId, id, cancellationToken))
                return ServiceResult<ConnectionView>.Fail("CREDENTIAL_REQUIRED", "Shopify dış yazmasını açmadan önce aktif mağaza tokenı kaydedilmelidir.", 422);
            var connectionTest = await db.PlatformCapabilities.AsNoTracking()
                .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == id && x.Code == MarketplaceCapabilities.ConnectionTest
                    && x.Environment == connection.Environment && x.StoreScope == connection.ExternalStoreId, cancellationToken);
            if (connection.LastSuccessAt is null || connectionTest?.SupportLevel != CapabilitySupportLevel.Supported)
                return ServiceResult<ConnectionView>.Fail("CONNECTION_TEST_REQUIRED", "Shopify dış yazmasını açmadan önce başarılı bağlantı testi gerekir.", 422);
            if (!await syncPolicies.HasVerifiedWriteEvidenceAsync(connection, cancellationToken,
                    MarketplaceCapabilities.PriceWrite,
                    MarketplaceCapabilities.InventoryWrite,
                    MarketplaceCapabilities.ProductWrite,
                    MarketplaceCapabilities.PublicationRead,
                    MarketplaceCapabilities.PublicationWrite))
                return ServiceResult<ConnectionView>
                    .Fail("SHOPIFY_WRITE_SCOPES_REQUIRED",
                        "Shopify ürün yayınlama ve fiyat-stok dış yazması için tokenında write_products, write_inventory, read_publications ve write_publications izinleri doğrulanmalıdır.",
                        422);
        }
        connection.DisplayName = command.DisplayName.Trim();
        if (correctsStoreId) await CorrectStoreIdAsync(connection, requestedStoreId!, cancellationToken);
        if (connection.PlatformCode == PlatformCodes.Trendyol)
        {
            var current = currentSettings ?? new ConnectionSettings("", false, invoiceCreationEnabled);
            if (correctsStoreId) current = current with { UserAgentIdentity = TrendyolUserAgentPolicy.For(requestedStoreId!) };
            connection.SettingsJson = JsonSerializer.Serialize(new ConnectionSettings(current.UserAgentIdentity, requestedExternalWrites, command.InvoiceCreationEnabled ?? invoiceCreationEnabled,
                command.InvoiceTrackingEnabled ?? current.InvoiceTrackingEnabled));
        }
        else if (connection.PlatformCode == "TRENDYOL_EFATURAM")
            connection.SettingsJson = JsonSerializer.Serialize(new TrendyolEFaturamConnectionSettings(requestedExternalWrites));
        else if (connection.PlatformCode == PlatformCodes.Hepsiburada)
            connection.SettingsJson = JsonSerializer.Serialize(new HepsiburadaConnectionSettings(requestedExternalWrites, command.InvoiceCreationEnabled ?? invoiceCreationEnabled,
                command.InvoiceTrackingEnabled ?? hepsiburadaSettings!.InvoiceTrackingEnabled));
        else if (connection.PlatformCode == PlatformCodes.N11)
        {
            var current = n11Settings!;
            connection.SettingsJson = JsonSerializer.Serialize(current with
            {
                ExternalWritesEnabled = requestedExternalWrites,
                InvoiceCreationEnabled = command.InvoiceCreationEnabled ?? current.InvoiceCreationEnabled,
                InvoiceTrackingEnabled = command.InvoiceTrackingEnabled ?? current.InvoiceTrackingEnabled,
                N11ShipmentTemplate = command.N11ShipmentTemplate is null ? current.N11ShipmentTemplate : string.IsNullOrWhiteSpace(command.N11ShipmentTemplate) ? null : command.N11ShipmentTemplate.Trim(),
                N11PreparingDay = command.N11PreparingDay ?? current.N11PreparingDay
            });
        }
        else if (connection.PlatformCode == PlatformCodes.Pazarama)
            connection.SettingsJson = JsonSerializer.Serialize(pazaramaSettings! with
            {
                ExternalWritesEnabled = requestedExternalWrites,
                InvoiceCreationEnabled = command.InvoiceCreationEnabled ?? pazaramaSettings.InvoiceCreationEnabled,
                InvoiceTrackingEnabled = command.InvoiceTrackingEnabled ?? pazaramaSettings.InvoiceTrackingEnabled
            });
        else if (connection.PlatformCode == PlatformCodes.PttAvm)
            connection.SettingsJson = JsonSerializer.Serialize(pttAvmSettings! with
            {
                ExternalWritesEnabled = requestedExternalWrites,
                InvoiceCreationEnabled = command.InvoiceCreationEnabled ?? pttAvmSettings.InvoiceCreationEnabled,
                InvoiceTrackingEnabled = command.InvoiceTrackingEnabled ?? pttAvmSettings.InvoiceTrackingEnabled
            });
        else if (connection.PlatformCode == PlatformCodes.Shopify)
            connection.SettingsJson = JsonSerializer.Serialize(shopifySettings! with
            {
                ExternalWritesEnabled = requestedExternalWrites,
                InvoiceCreationEnabled = command.InvoiceCreationEnabled ?? invoiceCreationEnabled,
                InvoiceTrackingEnabled = command.InvoiceTrackingEnabled ?? shopifySettings.InvoiceTrackingEnabled
            });
        else
            connection.SettingsJson = JsonSerializer.Serialize((shopifySettings ?? new(false)) with { ExternalWritesEnabled = requestedExternalWrites, InvoiceCreationEnabled = command.InvoiceCreationEnabled ?? invoiceCreationEnabled });

        if ((connection.PlatformCode is PlatformCodes.Trendyol or PlatformCodes.Hepsiburada or PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm) && currentExternalWrites && !requestedExternalWrites)
            await syncPolicies.DisableExternalWriteAutomationAsync(tenantId, id, cancellationToken);
        // B: switching the master on never sends what changed while it was off; before a store's first send that one brings everything.
        if ((connection.PlatformCode is PlatformCodes.Trendyol or PlatformCodes.Hepsiburada or PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm or PlatformCodes.Shopify)
            && requestedExternalWrites && !currentExternalWrites && connection.FirstSendState is null)
            await AutomaticPriceStockWrites.MarkCurrentValuesSentAsync(db, tenantId, id, connection.PlatformCode, cancellationToken);
        // Switched off by hand: the first send of a new store does not come by itself, and switching the writes on again starts none.
        if (currentExternalWrites && !requestedExternalWrites && connection.FirstSendState is not null) await syncPolicies.CallFirstSendOffAsync(connection, cancellationToken);

        connection.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        // The reports count the uninvoiced packages by it, the open periods too.
        if (invoiceTracked != MarketplaceInvoiceTrackingPolicy.IsTracked(connection.PlatformCode, connection.SettingsJson)) reports?.Forget(tenantId);
        return ServiceResult<ConnectionView>.Ok(views.Map(connection, await HasCredential(tenantId, id, cancellationToken)));
    }

    // A new store no test has passed yet: nothing was read from it or sent to it. New keys clear LastSuccessAt, so a read that succeeded under
    // the earlier ones is asked for too.
    private async Task<bool> NeverConnectedAsync(PlatformConnection connection, CancellationToken cancellationToken) =>
        connection is { OpeningState: ConnectionOpeningStates.New, Status: ConnectionStatus.Draft, LastSuccessAt: null }
        && !await db.SyncCursors.AnyAsync(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id && x.LastSuccessAt != null, cancellationToken)
        && !await db.Orders.AnyAsync(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id, cancellationToken);

    // The evidence rows carry the store they are for; what the wrong number answered says nothing about this one.
    private async Task CorrectStoreIdAsync(PlatformConnection connection, string storeId, CancellationToken cancellationToken)
    {
        foreach (var capability in await db.PlatformCapabilities.Where(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id).ToListAsync(cancellationToken))
        {
            capability.StoreScope = storeId;
            capability.BumpVersion();
        }
        connection.ExternalStoreId = storeId;
        (connection.LastTestedAt, connection.LastErrorCode, connection.LastErrorClass) = (null, null, null);
    }

    public async Task<ServiceResult<Guid>> EnqueueInitialDataSyncAsync(Guid tenantId, Guid id, string idempotencyKey, long expectedVersion, string correlationId, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id
            && (x.PlatformCode == PlatformCodes.Trendyol || x.PlatformCode == PlatformCodes.Shopify || x.PlatformCode == PlatformCodes.Hepsiburada || x.PlatformCode == PlatformCodes.N11 || x.PlatformCode == PlatformCodes.Pazarama
                || x.PlatformCode == PlatformCodes.PttAvm), cancellationToken);
        if (connection is null) return NotFound<Guid>();
        if (!ActiveIntegrationScope.Contains(connection.PlatformCode)) return Deferred<Guid>();
        if (connection.Version != expectedVersion) return Precondition<Guid>(connection.Version);
        if (connection.Status is not ("ACTIVE" or "VERIFIED")) return ServiceResult<Guid>.Fail("CONNECTION_INACTIVE", "İlk veri çekimi için bağlantıyı etkinleştirip bağlantı testini tamamlayın.", 422);
        if (!await HasCredential(tenantId, id, cancellationToken)) return ServiceResult<Guid>.Fail("CREDENTIAL_REQUIRED", "İlk veri çekimi için şifreli bağlantı bilgileri gerekir.", 422);

        var baseDedupPrefix = ManualReadWait.InitialSyncPrefix(id);
        var runPrefix = $"{baseDedupPrefix}{idempotencyKey}:";
        var replay = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == id && x.JobDedupKey.StartsWith(runPrefix))
            .OrderBy(x => x.CreatedAt)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (replay is { } existingJobId) return ServiceResult<Guid>.Ok(existingJobId);

        var inProgress = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == id && x.JobDedupKey.StartsWith(baseDedupPrefix)
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled))
            .OrderBy(x => x.CreatedAt)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (inProgress is { } activeJobId) return ServiceResult<Guid>.Ok(activeJobId);
        // It reads the lists and every order again: outside the installation's own workspace an hour lies between two whose orders were
        // read. One folded into another read (CoalescedCode) read nothing.
        var since = timeProvider.GetUtcNow() - ManualReadWait.Slow;
        if (!await HostWorkspace.IsHostAsync(db, tenantId, cancellationToken)
            && await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == id && x.JobDedupKey.StartsWith(baseDedupPrefix) && x.JobDedupKey.EndsWith(":orders")
                    && x.Status == JobStatus.Succeeded && x.CreatedAt > since && x.LastErrorCode != MarketplaceSyncExecutionLock.CoalescedCode)
                .MaxAsync(x => (DateTimeOffset?)x.CreatedAt, cancellationToken) is { } last)
            return ServiceResult<Guid>.Fail(ManualReadWait.Code, ManualReadWait.Message(connection.DisplayName, last - since), 409);

        var includeHepsiburadaCatalog = connection.PlatformCode != PlatformCodes.Hepsiburada
            || ShouldBootstrapHepsiburadaCatalogReferences(connection.Environment, configuration[$"{HepsiburadaOptions.SectionName}:ProductionCatalogBaseAddress"]);
        var plan = CreateInitialDataSyncPlan(connection.PlatformCode, id, includeHepsiburadaCatalog);
        if (plan.Count == 0) return ServiceResult<Guid>.Fail("INITIAL_SYNC_UNSUPPORTED", "Bu platform için ilk veri çekimi tanımlı değil.", 422);

        var runCorrelationId = $"{correlationId}:manual-initial-sync:{id:N}:{idempotencyKey}";
        activation.AddPlan(tenantId, id, plan, runPrefix, runCorrelationId, await HostWorkspace.IsAnotherAsync(db, tenantId, cancellationToken));
        await db.SaveChangesAsync(cancellationToken);
        var firstJob = db.IntegrationJobs.Local.First(x => x.TenantId == tenantId && x.ConnectionId == id && x.JobDedupKey.StartsWith(runPrefix));
        return ServiceResult<Guid>.Ok(firstJob.Id);
    }

    public async Task<ServiceResult<ConnectionView>> SetActiveAsync(Guid tenantId, Guid id, long expectedVersion, bool active, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id && x.Status != "DELETED"
            && (x.PlatformCode == PlatformCodes.Trendyol || x.PlatformCode == "TRENDYOL_EFATURAM" || x.PlatformCode == PlatformCodes.Shopify
                || x.PlatformCode == PlatformCodes.Hepsiburada || x.PlatformCode == PlatformCodes.N11 || x.PlatformCode == PlatformCodes.Pazarama || x.PlatformCode == PlatformCodes.PttAvm),
            cancellationToken);
        if (connection is null) return NotFound<ConnectionView>();
        if (!ActiveIntegrationScope.Contains(connection.PlatformCode) && active) return Deferred<ConnectionView>();
        if (connection.Version != expectedVersion) return Precondition<ConnectionView>(connection.Version);
        var (queueActivationBootstrap, joinsReopening) = (false, false);
        if (active)
        {
            // Hidden data is shown again through the data visibility switch, never by activating directly.
            if (connection.Status == "HIDDEN") return ServiceResult<ConnectionView>.Fail("CONNECTION_HIDDEN", "Verileri gizlenmiş bağlantı doğrudan etkinleştirilemez; önce verilerini yeniden gösterin.", 409);
            var connectionTestCode = ActiveIntegrationScope.IsMarketplace(connection.PlatformCode) ? MarketplaceCapabilities.ConnectionTest : InvoicingCapabilities.ConnectionTest;
            var connectionTest = await db.PlatformCapabilities.AsNoTracking()
                .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == id && x.Code == connectionTestCode
                    && x.Environment == connection.Environment && x.StoreScope == connection.ExternalStoreId, cancellationToken);
            if (connection.LastSuccessAt is null
                || connectionTest?.SupportLevel != CapabilitySupportLevel.Supported) return ServiceResult<ConnectionView>
                .Fail("CONNECTION_TEST_REQUIRED",
                    "Bağlantıyı etkinleştirmeden önce bağlantı testinin başarılı olması gerekir; önce Bağlantıyı Test Et'e basın.", 422);
            if (!ConnectionActivationPolicy.HasTestSinceDisabled(connection.LastSuccessAt, connection.DisabledAt))
                return ServiceResult<ConnectionView>.Fail("CONNECTION_TEST_REQUIRED", "Pasife alınan bağlantıyı yeniden etkinleştirmeden önce yeni bir bağlantı testi gerekir.", 422);
            if (await StoreClaims.RefusesOpeningAsync(db, configuration, connection, cancellationToken))
                return ServiceResult<ConnectionView>.Fail(StoreClaims.UsedElsewhereCode, StoreClaims.UsedElsewhereMessage, 409);
            // Re-activation after data was hidden or purged must always rebuild the
            // marketplace snapshot. Checking for remaining rows is not reliable:
            // reference snapshots can survive an operational data reset while the
            // connection is still missing orders/products/returns.
            // Under the reopening of its tenant, or left passive by it: the stock and product sends wait for this store's orders too.
            queueActivationBootstrap = ActiveIntegrationScope.IsMarketplace(connection.PlatformCode)
                && (connection.Status is not ("ACTIVE" or "VERIFIED") || await activation.IsFirstOpeningAsync(connection, cancellationToken));
            // One that is active already keeps what it waits for.
            joinsReopening = queueActivationBootstrap ? await TenantReopening.ConcernsAsync(db, connection, cancellationToken) : connection.ReopenState == ReopenStates.Reading;
            if (queueActivationBootstrap && !joinsReopening && await activation.WaitAsync(connection, cancellationToken) is { } wait)
                return ServiceResult<ConnectionView>.Fail(ManualReadWait.Code, ManualReadWait.OpeningMessage(connection.DisplayName, wait), 409);
            // The first send waits for the reads this opening queues.
            if (queueActivationBootstrap && connection.FirstSendState is { } send && send != FirstSendStates.Off) (connection.FirstSendState, connection.FirstSendAt) = (send == FirstSendStates.Starting ? null : FirstSendStates.Orders, null);
            var now = timeProvider.GetUtcNow();
            if (connection.OpeningState == ConnectionOpeningStates.New)
            {
                // The keys may have been typed days before they were accepted: what left the shelf meanwhile is not in the stock read now either.
                if (connection.ConnectedAt is not null) connection.ConnectedAt = now;
                if (FirstSendStates.Waits(connection.FirstSendState)) await NewStoreWrites.OpenAsync(db, syncPolicies, configuration, connection, now, cancellationToken);
            }
            if (connection is { ConnectedAt: not null, Status: not ConnectionStatus.Active }) await NewStoreWebhook.AskAsync(db, connection, now, cancellationToken);
            connection.OpeningState = null;
            connection.Status = "ACTIVE";
        }
        else
        {
            // One its owner switches off opens again only by its owner. What it was not given yet (New) it still gets then.
            if (connection.OpeningState == ConnectionOpeningStates.Waiting) connection.OpeningState = null;
            if (connection.Status != "DISABLED") connection.DisabledAt = timeProvider.GetUtcNow();
            connection.Status = "DISABLED";
        }
        if (connection.PlatformCode == "TRENDYOL_EFATURAM")
            connection.SettingsJson = JsonSerializer.Serialize(new TrendyolEFaturamConnectionSettings(ReadEfaturamSettings(connection).ExternalWritesEnabled));
        else if (connection.PlatformCode == PlatformCodes.Shopify)
            connection.SettingsJson = JsonSerializer.Serialize(ReadShopifySettings(connection) with { InvoiceCreationEnabled = MarketplaceInvoiceCreationPolicy.IsEnabled(connection.PlatformCode, connection.SettingsJson) });
        else if (connection.PlatformCode == PlatformCodes.Hepsiburada)
            connection.SettingsJson = JsonSerializer.Serialize(ReadHepsiburadaSettings(connection));
        (connection.ReopenState, connection.StatusBeforeTenantClose) = (joinsReopening ? ReopenStates.Reading : null, null);
        connection.BumpVersion();
        await using var transaction = joinsReopening ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        if (joinsReopening) await TenantReopening.HoldAsync(db, tenantId, timeProvider.GetUtcNow(), cancellationToken);
        if (queueActivationBootstrap)
        {
            await activation.QueueAsync(connection, cancellationToken);
        }
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        var webhookNotice = await ConnectionWebhookAsync(connection, active, cancellationToken);
        return ServiceResult<ConnectionView>.Ok(views.Map(connection, await HasCredential(tenantId, id, cancellationToken)) with { WebhookNotice = webhookNotice, WebhookNoticeCode = InstantNotificationTexts.NoticeCode(active, webhookNotice) });
    }

    // Pasife Al closes the connection's webhook at the marketplace and activation opens it again (the activation
    // bootstrap above reads what came meanwhile). Either way the connection's own change has been saved: a webhook that
    // could not follow comes back as a note, and the hourly upkeep tries again.
    private async Task<string?> ConnectionWebhookAsync(PlatformConnection connection, bool active, CancellationToken cancellationToken)
    {
        if (instantNotifications is null || connection.PlatformCode is not (PlatformCodes.Trendyol or PlatformCodes.Shopify or PlatformCodes.Hepsiburada)) return null;
        var correlationId = $"connection-{(active ? "activate" : "deactivate")}:{connection.Id:N}:{connection.Version}";
        try
        {
            return active
                ? await instantNotifications.ResumeAfterActivationAsync(connection.TenantId, connection.Id, correlationId, cancellationToken)
                : await instantNotifications.PauseForInactiveConnectionAsync(connection.TenantId, connection.Id, correlationId, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return active
                ? "Webhook açılamadı. Webhook bölümünden Webhook'u Aç'a basın; panel saatte bir yeniden dener."
                : "Webhook kapatılamadı. Webhook bölümünden Webhook'u Kapat'a basın; panel saatte bir yeniden dener.";
        }
    }

    public async Task<ServiceResult<IReadOnlyList<CapabilityView>>> CapabilitiesAsync(Guid tenantId, Guid id, CancellationToken cancellationToken)
    {
        var connectionCodes = PlatformProfile.ConnectionCodes;
        var connection = await db.PlatformConnections.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id && x.Status != "DELETED"
            && connectionCodes.Contains(x.PlatformCode), cancellationToken);
        if (connection is null) return NotFound<IReadOnlyList<CapabilityView>>();
        await EnsureCapabilityRowsAsync(connection, cancellationToken);
        var capabilities = await db.PlatformCapabilities.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == id).OrderBy(x => x.Code).ToListAsync(cancellationToken);
        var rows = capabilities.Select(x => new CapabilityView(x.Code, x.SupportLevel.ToString().ToUpperInvariant(), x.ApiVersion, x.Environment, x.StoreScope, x.SourceUrl, x.VerifiedAt, x.ConstraintsJson, x.EvidenceNote, x.Version,
            CapabilityEvidencePolicy.IsVerifiedWriteCapability(x, connection, x.Code))).ToList();
        return ServiceResult<IReadOnlyList<CapabilityView>>.Ok(rows);
    }

    // The cursor a policy row is judged by. A reconciliation tier reads its own cursor (ReconciliationTierPolicy) once a
    // run of the tier has ended on it (a success or a failure; a row only attempted would show the flow offline); until
    // then, and for every other flow, the cursor its job writes.
    internal static SyncCursor? PolicyCursor(string resourceType, IReadOnlyCollection<SyncCursor> cursors)
    {
        if (ReconciliationTierPolicy.IsTierPolicy(resourceType)
            && cursors.FirstOrDefault(candidate => candidate.ResourceType == resourceType.Trim().ToUpperInvariant()) is { } tier
            && (tier.LastSuccessAt is not null || tier.ConsecutiveFailureCount > 0))
            return tier;
        var cursorResourceType = MarketplaceSyncPolicyRules.CursorResourceType(resourceType);
        return cursors.FirstOrDefault(candidate => candidate.ResourceType == cursorResourceType)
            ?? cursors.FirstOrDefault(candidate => candidate.ResourceType == resourceType);
    }

    // What the completion markers already kept say about a flow (MarketplaceSyncCoverage); null where the flow keeps none.
    // Reconciliation tiers: the tier cursor's CoveredThrough. Trendyol finance: the coverage its last finished run reached
    // (CoveredThrough at its run time; refused transaction types make it partial). Trendyol invoice check: the end of
    // its last full sweep (every six hours). Listing verification: the last FULL scan; a short one is partial.
    // Reference lists: each list the scheduled read keeps is judged by its own interval (the brand list is read weekly
    // since 4 Dec 2026) and the one that goes stale first counts; an unread list says nothing. Live 6 Dec 2026: Trendyol
    // and Pazarama showed "Gecikiyor" two days after each weekly brand read, while the daily interval judged that list.
    internal sealed record CoverageInputs(MarketplaceFinanceSyncState? Finance, IReadOnlyDictionary<string, DateTimeOffset> ReferenceFetched);

    internal static MarketplaceSyncCoverage? Coverage(string resourceType, string platformCode, SyncCursor? policyCursor, IReadOnlyCollection<SyncCursor> cursors, CoverageInputs inputs, TimeSpan expectedCadence, int? intervalSeconds = null)
    {
        var type = resourceType.Trim().ToUpperInvariant();
        var platform = platformCode.Trim().ToUpperInvariant();
        if (ReconciliationTierPolicy.IsTierPolicy(type))
            return policyCursor is not null && policyCursor.ResourceType == type ? new(policyCursor.CoveredThrough, expectedCadence) : null;
        switch (type)
        {
            case "FINANCE" when platform == PlatformCodes.Trendyol && inputs.Finance is { } finance:
                DateTimeOffset? finished = finance.CoveredThrough is { } through && finance.LastSyncedAt is { } synced ? (through < synced ? through : synced) : null;
                return new(finished, expectedCadence, !string.IsNullOrWhiteSpace(finance.RejectedTypes));
            case "ORDER_INVOICE_RECONCILIATION" when platform == PlatformCodes.Trendyol:
                return cursors.FirstOrDefault(x => x.ResourceType == TrendyolInvoiceReconciliationPolicy.SweepCursorResource) is { LastSuccessAt: { } swept }
                    ? new(swept, TrendyolInvoiceReconciliationPolicy.SweepInterval + expectedCadence) : null;
            case ListingVerificationPolicy.ResourceType:
                if (cursors.FirstOrDefault(x => x.ResourceType == ListingVerificationPolicy.StateCursorResource) is not { } stateCursor) return null;
                var state = ListingVerificationState.Parse(stateCursor.OpaqueCursor);
                return new(state.FullCompletedAt, expectedCadence, state.LastRunShort == true);
            case "REFERENCE_DATA":
                // intervalSeconds: the policy's interval without its jitter (the expected cadence when not given).
                var policySeconds = Math.Max(0, intervalSeconds ?? (int)expectedCadence.TotalSeconds);
                return ScheduledJobProducer.ScheduledReferenceResources(platform)
                    .Where(inputs.ReferenceFetched.ContainsKey)
                    .Select(resource => new MarketplaceSyncCoverage(inputs.ReferenceFetched[resource],
                        expectedCadence + TimeSpan.FromSeconds(ReferenceReadSchedulePolicy.ListIntervalSeconds(resource, policySeconds) - policySeconds)))
                    .MinBy(list => list.CompletedAt!.Value + list.ExpectedEvery + list.ExpectedEvery);
            default:
                return null;
        }
    }

    public async Task<ServiceResult<CreatedWebhookSubscription>> CreateWebhookAsync(Guid tenantId, Guid id, CreateWebhookSubscriptionCommand command, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id && x.Status != "DELETED"
                && (x.PlatformCode == PlatformCodes.Trendyol || x.PlatformCode == PlatformCodes.Shopify || x.PlatformCode == PlatformCodes.Hepsiburada), cancellationToken);
        if (connection is null) return NotFound<CreatedWebhookSubscription>();
        if (!ActiveIntegrationScope.Contains(connection.PlatformCode)) return Deferred<CreatedWebhookSubscription>();
        var type = command.AuthenticationType.Trim().ToUpperInvariant();
        WebhookVerifierPayload payload;
        if (type == "API_KEY" && !string.IsNullOrWhiteSpace(command.ApiKey)) payload = new(null, null, command.ApiKey, null);
        else if (type == "BASIC_AUTHENTICATION" && !string.IsNullOrWhiteSpace(command.Username) && !string.IsNullOrWhiteSpace(command.Password)) payload = new(command.Username, command.Password, null, null);
        else return Invalid<CreatedWebhookSubscription>("authenticationType", connection.PlatformCode == PlatformCodes.Shopify
            ? "Shopify için API_KEY alanına webhook signing secret zorunludur."
            : "API_KEY için apiKey; BASIC_AUTHENTICATION için username ve password zorunludur.");
        var routeToken = TokenHasher.NewToken();
        var subscription = new WebhookSubscription
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = id,
            RouteTokenHash = tokenHasher.Hash(routeToken),
            AuthenticationType = type,
            ProtectedVerifierSecret = BoundSecret.ProtectForConnection(_webhookProtector, tenantId, id, JsonSerializer.Serialize(payload)),
            Status = "ACTIVE",
            Version = 1
        };
        db.WebhookSubscriptions.Add(subscription); await db.SaveChangesAsync(cancellationToken); return ServiceResult<CreatedWebhookSubscription>.Ok(new(Map(subscription), connection.PublicId, routeToken));
    }

    // A subscription made here hands out a route token and a verifier secret that stay valid until revoked; the
    // receiver accepts only ACTIVE rows, so a revoked one is refused on its next delivery. Subscriptions registered
    // on the marketplace (instant notifications) are switched off there, so the remote one is removed too.
    public async Task<ServiceResult<WebhookSubscriptionView>> RevokeWebhookAsync(Guid tenantId, Guid id, Guid subscriptionId, CancellationToken cancellationToken)
    {
        var subscription = await db.WebhookSubscriptions.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == id && x.Id == subscriptionId, cancellationToken);
        if (subscription is null) return NotFound<WebhookSubscriptionView>();
        if (subscription.ExternalSubscriptionId is not null && subscription.Status == "ACTIVE")
            return ServiceResult<WebhookSubscriptionView>.Fail("WEBHOOK_MANAGED_BY_INSTANT_NOTIFICATIONS", "Bu bildirim kaydı anlık bildirimler ayarından kapatılır.", 409);
        if (subscription.Status != "DELETED")
        {
            subscription.Status = "DELETED";
            subscription.BumpVersion();
            await db.SaveChangesAsync(cancellationToken);
        }
        return ServiceResult<WebhookSubscriptionView>.Ok(Map(subscription));
    }

    private Task<PlatformConnection?> Find(Guid tenantId, Guid id, CancellationToken cancellationToken) =>
        db.PlatformConnections.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id && x.Status != "DELETED"
                && (x.PlatformCode == PlatformCodes.Trendyol || x.PlatformCode == "TRENDYOL_EFATURAM" || x.PlatformCode == PlatformCodes.Shopify
                    || x.PlatformCode == PlatformCodes.Hepsiburada || x.PlatformCode == PlatformCodes.N11 || x.PlatformCode == PlatformCodes.Pazarama || x.PlatformCode == PlatformCodes.PttAvm),
                cancellationToken);
    private async Task EnsureCapabilityRowsAsync(PlatformConnection connection, CancellationToken cancellationToken)
    {
        var expected = CapabilityCodesFor(connection.PlatformCode);
        var existing = await db.PlatformCapabilities.Where(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id).Select(x => x.Code).ToListAsync(cancellationToken);
        var missing = expected.Except(existing, StringComparer.Ordinal).ToArray();
        // A look at the firm's panel writes nothing (SupportView): it is shown what is there.
        if (missing.Length == 0 || SupportView.IsOpen) return;
        db.PlatformCapabilities.AddRange(missing.Select(code => new PlatformCapability
        {
            Id = Guid.CreateVersion7(),
            TenantId = connection.TenantId,
            ConnectionId = connection.Id,
            Code = code,
            SupportLevel = CapabilitySupportLevel.Unknown,
            ApiVersion = connection.ApiVersion,
            Environment = connection.Environment,
            StoreScope = connection.ExternalStoreId,
            EvidenceNote = "Bu capability sonradan eklendi; Stage/SIT kanıtı bekleniyor.",
            Version = 1
        }));
        await db.SaveChangesAsync(cancellationToken);
    }
    internal const string ScopeImmutableMessage = "Ortam ya da mağaza değiştirilemez; yeni bir bağlantı ekleyin.";

    private static ServiceResult<ConnectionView> ScopeImmutable(string field) =>
        ServiceResult<ConnectionView>.Fail("CONNECTION_SCOPE_IMMUTABLE", ScopeImmutableMessage, 422, new Dictionary<string, string[]> { [field] = [ScopeImmutableMessage] });

    private Task<bool> HasCredential(Guid tenantId, Guid id, CancellationToken cancellationToken) => db.PlatformCredentials.AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == id && x.RevokedAt == null, cancellationToken);
    internal static IReadOnlyList<InitialDataSyncJobPlanItem> ActivationReads(string platformCode, string? environment, Guid connectionId)
    {
        var platform = platformCode.Trim().ToUpperInvariant();
        var reads = new List<InitialDataSyncJobPlanItem>();
        if (PlatformProfile.TryOf(platform)?.Questions is not null)
            reads.Add(new(MarketplaceJobTypes.QuestionSync, "questions", JsonSerializer.Serialize(new { connectionId, kind = (string?)null })));
        // The finance reads run on production stores only (each handler refuses the others).
        var finance = platform switch
        {
            PlatformCodes.Trendyol => MarketplaceJobTypes.TrendyolFinanceSync,
            PlatformCodes.Hepsiburada => MarketplaceJobTypes.HepsiburadaFinanceSync,
            PlatformCodes.N11 => MarketplaceJobTypes.N11SettlementSync,
            PlatformCodes.Pazarama => MarketplaceJobTypes.PazaramaFinanceSync,
            _ => null
        };
        if (finance is not null && string.Equals(environment, "PRODUCTION", StringComparison.OrdinalIgnoreCase))
            reads.Add(new(finance, "finance", JsonSerializer.Serialize(new { connectionId })));
        return reads;
    }

    internal sealed record InitialDataSyncJobPlanItem(string JobType, string KeySuffix, string PayloadJson);

    internal static IReadOnlyList<InitialDataSyncJobPlanItem> CreateInitialDataSyncPlan(string platformCode, Guid connectionId, bool includeHepsiburadaCatalog)
    {
        var platform = platformCode.Trim().ToUpperInvariant();
        var jobs = new List<InitialDataSyncJobPlanItem>();
        if (!ActiveIntegrationScope.IsMarketplace(platform)) return jobs;
        // The marketplace lists the panel needs before mapping and publishing (ConnectionReferencePlan): the category
        // tree everywhere (Shopify: the store's own product types; PTT AVM: a tree only), the brand list on Trendyol and
        // Pazarama (product create needs the brand mapping). The tree read then queues the field and value lists of the
        // categories already mapped on this connection, so a re-activated connection has them again too.
        // They come after the orders: the store's own reads of new orders wait for its first one (FirstReads), and a list may take minutes.
        var referenceType = MarketplaceJobTypes.ForPlatform(platform, MarketplaceJobTypes.ReferenceSync);
        var references = ConnectionReferencePlan.RootResources(platform, includeHepsiburadaCatalog)
            .Select(resource => new InitialDataSyncJobPlanItem(referenceType, resource.ToLowerInvariant(),
                ConnectionReferencePlan.RootPayload(connectionId, resource, resource == "CATEGORIES" && ConnectionReferencePlan.SupportsCategoryAttributes(platform))))
            .ToList();
        var orderType = MarketplaceJobTypes.ForPlatform(platform, MarketplaceJobTypes.OrderRecoverySync);
        jobs.Add(new(orderType, FirstReads.Orders, JsonSerializer.Serialize(new { connectionId, externalOrderId = (string?)null, full = true })));

        // A product import is never part of this plan: Verileri Çek and an activation started a full Hepsiburada catalog
        // scan nobody asked for (26 Oct 2026). Products come in from the product import page, with its own options.
        if (CreateReturnActivationBootstrap(platform, connectionId) is { } initialReturns)
            jobs.Add(new(initialReturns.JobType, FirstReads.Returns, initialReturns.PayloadJson));
        jobs.AddRange(references);
        return jobs;
    }

    internal static (string JobType, string PayloadJson)? CreateReturnActivationBootstrap(string platformCode, Guid connectionId)
    {
        var normalizedPlatform = platformCode.Trim().ToUpperInvariant();
        // n11, Pazarama, PTT AVM and Shopify returns are part of the first import too, instead of waiting for the first
        // scheduled read.
        if (!ActiveIntegrationScope.IsMarketplace(normalizedPlatform)) return null;
        return (
            MarketplaceJobTypes.ForPlatform(normalizedPlatform, MarketplaceJobTypes.ReturnSync),
            JsonSerializer.Serialize(new { connectionId, forceFull = true }));
    }

    internal static bool ShouldBootstrapHepsiburadaCatalogReferences(string environment, string? productionCatalogBaseAddress)
    {
        if (string.Equals(environment, "STAGE", StringComparison.OrdinalIgnoreCase)) return true;
        var resolvedBaseAddress = string.IsNullOrWhiteSpace(productionCatalogBaseAddress)
            ? "https://mpop.hepsiburada.com/product/"
            : productionCatalogBaseAddress;
        return string.Equals(environment, "PRODUCTION", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(resolvedBaseAddress, UriKind.Absolute, out var address)
            && address.Scheme == Uri.UriSchemeHttps;
    }
    internal static SyncPolicyView Map(ConnectionSyncPolicy x) =>
        new(x.Id, x.ResourceType, x.IntervalSeconds, x.OverlapSeconds, x.JitterSeconds, x.Enabled, x.Version,
            RequiresExternalWrites: MarketplaceSyncPolicyRules.RequiresExternalWrites(x.ResourceType));
    private static WebhookSubscriptionView Map(WebhookSubscription x) => new(x.Id, x.AuthenticationType, x.Status, x.ExternalSubscriptionId, x.VerifiedAt, x.LastReceivedAt, x.Version);
    internal static ConnectionSettings ReadSettings(PlatformConnection value) { try { return JsonSerializer.Deserialize<ConnectionSettings>(value.SettingsJson) ?? new("", false); } catch (JsonException) { return new("", false); } }
    internal static ShopifyConnectionSettings ReadShopifySettings(PlatformConnection value)
    {
        // Settings stored before the invoice switch carry none, and for Shopify that reads as off (the policy); the record's own default
        // would turn it on with the next save of any other setting.
        var invoices = MarketplaceInvoiceCreationPolicy.IsEnabled(value.PlatformCode, value.SettingsJson);
        try { return (JsonSerializer.Deserialize<ShopifyConnectionSettings>(value.SettingsJson) ?? new(false)) with { InvoiceCreationEnabled = invoices }; }
        catch (JsonException) { return new(false, invoices); }
    }
    internal static HepsiburadaConnectionSettings ReadHepsiburadaSettings(PlatformConnection value)
    {
        try
        {
            return JsonSerializer.Deserialize<HepsiburadaConnectionSettings>(value.SettingsJson)
        ?? new(false, MarketplaceInvoiceCreationPolicy.IsEnabled(value.PlatformCode, value.SettingsJson));
        }
        catch (JsonException) { return new(false, MarketplaceInvoiceCreationPolicy.IsEnabled(value.PlatformCode, value.SettingsJson)); }
    }
    internal static N11ConnectionSettings ReadN11Settings(PlatformConnection value) { try { return JsonSerializer.Deserialize<N11ConnectionSettings>(value.SettingsJson) ?? new(false); } catch (JsonException) { return new(false); } }
    internal static PazaramaConnectionSettings ReadPazaramaSettings(PlatformConnection value) { try { return JsonSerializer.Deserialize<PazaramaConnectionSettings>(value.SettingsJson) ?? new(false); } catch (JsonException) { return new(false); } }
    internal static PttAvmConnectionSettings ReadPttAvmSettings(PlatformConnection value) { try { return JsonSerializer.Deserialize<PttAvmConnectionSettings>(value.SettingsJson) ?? new(false); } catch (JsonException) { return new(false); } }
    internal static string[] CapabilityCodesFor(string platformCode) => platformCode switch
    {
        PlatformCodes.Trendyol => TrendyolCapabilityCodes,
        PlatformCodes.Shopify => ShopifyCapabilityCodes,
        PlatformCodes.Hepsiburada => HepsiburadaCapabilityCodes,
        PlatformCodes.N11 => N11CapabilityCodes,
        PlatformCodes.Pazarama => PazaramaCapabilityCodes,
        PlatformCodes.PttAvm => PttAvmCapabilityCodes,
        _ => EfaturamCapabilityCodes
    };
    internal static TrendyolEFaturamConnectionSettings ReadEfaturamSettings(PlatformConnection value)
    {
        try
        {
            return JsonSerializer.Deserialize<TrendyolEFaturamConnectionSettings>(value.SettingsJson)
        ?? new(false);
        }
        catch (JsonException) { return new(false); }
    }
    internal static string Mask(string value) => value.Length <= 4 ? "****" : $"****{value[^4..]}";
    internal static string N11InvalidCharacters(string field) => $"N11 {field} değerinde geçersiz karakter var. Değeri N11 satıcı panelindeki Hesabım → API Hesapları ekranından yeniden kopyalayın; yalnız harf, rakam ve işaretler kullanılabilir.";
    internal static string PazaramaInvalidCharacters(string field) =>
        $"Pazarama {field} değerinde geçersiz karakter var. Değeri Pazarama satıcı panelindeki Hesabım → Entegrasyon Bilgileri ekranından yeniden kopyalayın; yalnız harf, rakam ve işaretler kullanılabilir.";
    internal static string PttAvmInvalidCharacters(string field) =>
        $"PttAVM {field} değerinde geçersiz karakter var. Değeri PttAVM satıcı panelindeki Hesap Yönetimi › Entegrasyon Bilgileri ekranından yeniden kopyalayın; yalnız harf, rakam ve işaretler kullanılabilir.";
    internal const string PttAvmStoreIdMessage = Adapters.PttAvm.PttAvmErrorAdvice.StoreIdInvalid;
    internal static string? PttAvmStoreId(string? value) => Adapters.PttAvm.PttAvmHttpClient.StoreId(value);
    // The API password is sent as typed (PasswordText): only invisible characters a copy may bring along and the
    // surrounding spaces are dropped; a control character can never be part of it.
    internal static string? PttAvmPasswordValue(string? value)
    {
        if (value is null) return null;
        var cleaned = new string(value.Where(character => character is not ('​' or '‌' or '‍' or '⁠' or '﻿')).ToArray()).Trim();
        return cleaned.Length > 0 && !cleaned.Any(char.IsControl) ? cleaned : null;
    }
    internal static string? NormalizeShopifyStore(string value)
    {
        var normalized = value.Trim().ToLowerInvariant();
        if (normalized.StartsWith("https://", StringComparison.Ordinal)) normalized = normalized[8..];
        else if (normalized.StartsWith("http://", StringComparison.Ordinal)) normalized = normalized[7..];
        if (normalized.EndsWith("/", StringComparison.Ordinal)) normalized = normalized[..^1];
        const string suffix = ".myshopify.com";
        if (normalized.EndsWith(suffix, StringComparison.Ordinal)) normalized = normalized[..^suffix.Length];
        return IsValidShopifyStore(normalized) ? normalized : null;
    }
    private static bool IsValidShopifyStore(string shop) => shop.Length is >= 3 and <= 100
        && shop[0] is >= 'a' and <= 'z' or >= 'A' and <= 'Z'
        && shop[^1] is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9'
        && shop.All(value => value is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-');
    internal static string MaskEmail(string value) { var separator = value.IndexOf('@'); return separator <= 1 ? "***" : value[..1] + "***" + value[separator..]; }

    internal static ServiceResult<T> Invalid<T>(string field, string message) => ServiceResult<T>.Fail("VALIDATION_FAILED", message, 422, new Dictionary<string, string[]> { [field] = [message] });
    internal static ServiceResult<T> Deferred<T>() => ServiceResult<T>.Fail("PLATFORM_OUT_OF_SCOPE", "Bu platform için işlem henüz desteklenmiyor.", 409);
    internal static ServiceResult<T> NotFound<T>() => ServiceResult<T>.Fail("RESOURCE_NOT_FOUND", "Kayıt bulunamadı.", 404);
    internal static ServiceResult<T> Precondition<T>(long version) => ServiceResult<T>.Fail("CONCURRENCY_CONFLICT", "Kayıt siz düzenlerken başka bir işlemle güncellendi. Sayfayı yenileyip tekrar deneyin.", 412);
    internal sealed record CredentialPayload(string ApiKey, string ApiSecret);
    // InvoiceTrackingEnabled (every marketplace record below): the stored "Fatura Takibi" choice, on when the settings do not hold it;
    // every save keeps it. What counts is MarketplaceInvoiceTrackingPolicy.IsTracked.
    internal sealed record ConnectionSettings(string UserAgentIdentity, bool ExternalWritesEnabled, bool InvoiceCreationEnabled = true, bool InvoiceTrackingEnabled = true);
    // OrderCosts: what an order of the store costs its shop (StoreOrderCosts), saved from Sipariş Masrafları; every other save keeps it.
    internal sealed record ShopifyConnectionSettings(bool ExternalWritesEnabled, bool InvoiceCreationEnabled = true,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? OrderCosts = null, bool InvoiceTrackingEnabled = true);
    // Hepsiburada settings stored before this switch existed carry no InvoiceCreationEnabled; the invoicing flow has
    // always read that as on (MarketplaceInvoiceCreationPolicy) and Hepsiburada invoices were issued and delivered that
    // way, so the default keeps it on.
    internal sealed record HepsiburadaConnectionSettings(bool ExternalWritesEnabled, bool InvoiceCreationEnabled = true, bool InvoiceTrackingEnabled = true);
    // Invoice creation stays off until the n11 invoice-link phase is live. The shipment
    // template (the template name in the n11 seller panel) and preparing day are written
    // into every n11 product create; n11 requires both.
    internal sealed record N11ConnectionSettings(bool ExternalWritesEnabled, bool InvoiceCreationEnabled = false, string? N11ShipmentTemplate = null,
        int N11PreparingDay = N11ProductPublicationComposer.DefaultPreparingDay, bool InvoiceTrackingEnabled = true);
    // Pazarama invoice creation stays off until its invoice-link phase is live; Pazarama
    // contracted cargo is the only cargo model (docs/PAZARAMA-ENTEGRASYON-PLANI.md §2).
    internal sealed record PazaramaConnectionSettings(bool ExternalWritesEnabled, bool InvoiceCreationEnabled = false, bool InvoiceTrackingEnabled = true);
    // PTT AVM starts with external writes and invoice creation off; each write is opened with the owner's
    // approval (docs/PTTAVM-ENTEGRASYON-PLANI.md §5.3).
    internal sealed record PttAvmConnectionSettings(bool ExternalWritesEnabled, bool InvoiceCreationEnabled = false, bool InvoiceTrackingEnabled = true);
    internal sealed record PttAvmCredentialPayload(string Username, string Password);
    private sealed record WebhookVerifierPayload(string? Username, string? Password, string? ApiKey, string? ClientSecret);
}
