using System.Text.Json;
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
    TokenHasher tokenHasher, TimeProvider timeProvider, IConfiguration configuration, IInstantNotificationService? instantNotifications = null)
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
    private static readonly HashSet<string> ResourceTypes = new(StringComparer.Ordinal) { "ORDERS", "ORDER_RECOVERY", "ORDER_LIFECYCLE",
        "ORDER_RECONCILE_SHORT", "ORDER_RECONCILE_MEDIUM", "ORDER_RECONCILE_DAILY", "ORDER_INVOICE_RECONCILIATION", "RETURNS", "RETURN_LIFECYCLE",
        "RETURN_RECONCILE_SHORT", "RETURN_RECONCILE_MEDIUM", "RETURN_RECONCILE_DAILY", "STOCK_RECONCILE_SHORT", "STOCK_RECONCILE_MEDIUM",
        "STOCK_RECONCILE_DAILY", "REFERENCE_DATA", "QUESTIONS", "FINANCE", MarketplaceExternalWritePolicies.Price,
        MarketplaceExternalWritePolicies.Stock, MarketplaceExternalWritePolicies.Shipment, MarketplaceExternalWritePolicies.Return,
        MarketplaceExternalWritePolicies.Manual, ListingVerificationPolicy.ResourceType };
    private readonly IDataProtector _credentialProtector = dataProtection.CreateProtector(BoundSecret.CredentialPurpose);
    private readonly IDataProtector _webhookProtector = dataProtection.CreateProtector("MarketplaceHub.WebhookVerifier.v1");

    public async Task<PageResult<ConnectionView>> ListAsync(Guid tenantId, int limit, string? after, CancellationToken cancellationToken)
    {
        var afterId = Decode(after);
        var query = db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Status != "DELETED"
                && (x.PlatformCode == PlatformCodes.Trendyol || x.PlatformCode == "TRENDYOL_EFATURAM" || x.PlatformCode == PlatformCodes.Shopify
                    || x.PlatformCode == PlatformCodes.Hepsiburada || x.PlatformCode == PlatformCodes.N11 || x.PlatformCode == PlatformCodes.Pazarama || x.PlatformCode == PlatformCodes.PttAvm));
        if (afterId != Guid.Empty) query = query.Where(x => x.Id.CompareTo(afterId) > 0);
        var rows = await query.OrderBy(x => x.Id).Take(limit + 1).ToListAsync(cancellationToken);
        var credentialIds = await ActiveCredentialConnectionIds(tenantId, rows.Select(x => x.Id), cancellationToken);
        var errorTimes = await LastErrorTimesAsync(tenantId, rows, cancellationToken);
        return Page(rows, limit, x => Map(x, credentialIds.Contains(x.Id)) with { LastErrorAt = errorTimes.GetValueOrDefault(x.Id) });
    }

    // When the connection's current error code was last seen: the newest failed job attempt of that connection with
    // the same code in the last 30 days. Only connections that carry an error code are looked up.
    private async Task<Dictionary<Guid, DateTimeOffset?>> LastErrorTimesAsync(Guid tenantId, IReadOnlyCollection<PlatformConnection> connections, CancellationToken cancellationToken)
    {
        var failing = connections.Where(x => !string.IsNullOrWhiteSpace(x.LastErrorCode)).ToDictionary(x => x.Id, x => x.LastErrorCode!);
        if (failing.Count == 0) return [];
        var ids = failing.Keys.ToArray();
        var codes = failing.Values.Distinct(StringComparer.Ordinal).ToArray();
        var since = timeProvider.GetUtcNow().AddDays(-30);
        var rows = await (from attempt in db.JobAttempts.AsNoTracking()
                          join job in db.IntegrationJobs.AsNoTracking() on new { attempt.TenantId, attempt.JobId } equals new { job.TenantId, JobId = job.Id }
                          where attempt.TenantId == tenantId && job.ConnectionId != null && ids.Contains(job.ConnectionId!.Value)
                              && attempt.StartedAt >= since && !attempt.Succeeded && attempt.ErrorCode != null && codes.Contains(attempt.ErrorCode)
                          group attempt by new { ConnectionId = job.ConnectionId!.Value, attempt.ErrorCode } into grouped
                          select new { grouped.Key.ConnectionId, grouped.Key.ErrorCode, At = grouped.Max(x => x.CompletedAt ?? x.StartedAt) })
            .ToListAsync(cancellationToken);
        return rows.Where(row => failing.TryGetValue(row.ConnectionId, out var code) && string.Equals(code, row.ErrorCode, StringComparison.Ordinal))
            .ToDictionary(row => row.ConnectionId, row => (DateTimeOffset?)row.At);
    }

    public async Task<ServiceResult<ConnectionView>> CreateAsync(Guid tenantId, CreateConnectionCommand command, CancellationToken cancellationToken)
    {
        var platform = string.IsNullOrWhiteSpace(command.PlatformCode) ? PlatformCodes.Trendyol : command.PlatformCode.Trim().ToUpperInvariant();
        if (!ActiveIntegrationScope.Contains(platform)) return Invalid<ConnectionView>("platformCode", "Desteklenmeyen platform bağlantısı.");
        var requestedEnvironment = command.Environment.Trim().ToUpperInvariant();
        if (requestedEnvironment is not ("STAGE" or "PRODUCTION")) return Invalid<ConnectionView>("environment", "Ortam yalnız STAGE veya PRODUCTION olabilir.");
        if (platform == PlatformCodes.Shopify && requestedEnvironment != "PRODUCTION") return Invalid<ConnectionView>("environment", "Shopify bağlantısı yalnız Canlı ortamda oluşturulabilir.");
        if (platform == PlatformCodes.N11 && requestedEnvironment != "PRODUCTION") return Invalid<ConnectionView>("environment", "N11'in test ortamı yok; bağlantı yalnız Canlı ortamda oluşturulabilir.");
        if (platform == PlatformCodes.Pazarama && requestedEnvironment != "PRODUCTION") return Invalid<ConnectionView>("environment", "Pazarama'nın test ortamı yok; bağlantı yalnız Canlı ortamda oluşturulabilir.");
        if (platform == PlatformCodes.PttAvm && requestedEnvironment != "PRODUCTION") return Invalid<ConnectionView>("environment", "PttAVM'nin test ortamı yok; bağlantı yalnız Canlı ortamda oluşturulabilir.");
        var environment = platform is PlatformCodes.Shopify or PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm ? "PRODUCTION" : requestedEnvironment;
        var apiVersion = command.ApiVersion.Trim();
        if (platform == PlatformCodes.Trendyol && !string.Equals(apiVersion, "V2", StringComparison.OrdinalIgnoreCase)) return Invalid<ConnectionView>("apiVersion", "Trendyol marketplace bağlantısı yalnız Product Integration V2 kullanır.");
        if (platform == PlatformCodes.Shopify && !string.Equals(apiVersion, "2026-10", StringComparison.OrdinalIgnoreCase)) return Invalid<ConnectionView>("apiVersion", "Shopify bağlantısı yalnız GraphQL Admin API 2026-10 kullanır.");
        if (platform == PlatformCodes.Hepsiburada && !string.Equals(apiVersion, "V1.0", StringComparison.OrdinalIgnoreCase)) return Invalid<ConnectionView>("apiVersion", "Hepsiburada bağlantısı sipariş/listeleme API sürümü V1.0 ile pinlenmelidir.");
        if (platform == PlatformCodes.N11 && !string.Equals(apiVersion, "V1", StringComparison.OrdinalIgnoreCase)) return Invalid<ConnectionView>("apiVersion", "N11 bağlantısı REST API sürümü V1 ile pinlenmelidir.");
        if (platform == PlatformCodes.Pazarama && !string.Equals(apiVersion, "V1", StringComparison.OrdinalIgnoreCase)) return Invalid<ConnectionView>("apiVersion", "Pazarama bağlantısı API sürümü V1 ile pinlenmelidir.");
        if (platform == PlatformCodes.PttAvm && !string.Equals(apiVersion, "V1", StringComparison.OrdinalIgnoreCase)) return Invalid<ConnectionView>("apiVersion", "PttAVM bağlantısı API sürümü V1 ile pinlenmelidir.");
        if (platform == "TRENDYOL_EFATURAM" && !string.Equals(apiVersion, "1.0.0", StringComparison.OrdinalIgnoreCase)) return Invalid<ConnectionView>("apiVersion", "E-Faturam bağlantısı doğrulanmış doküman sürümü 1.0.0 ile pinlenmelidir.");
        if (string.IsNullOrWhiteSpace(command.DisplayName) || string.IsNullOrWhiteSpace(command.ExternalStoreId) || platform == PlatformCodes.Trendyol
            && string.IsNullOrWhiteSpace(command.UserAgentIdentity)) return Invalid<ConnectionView>("connection",
            "Ad ve mağaza kapsamı; Trendyol için ayrıca User-Agent kimliği zorunludur.");
        // Owner decision: a format other than "SatıcıID - FirmaAdı" is only a warning. An identity that cannot be sent
        // as a header at all (Turkish letters, control characters) is refused, since every request would fail.
        if (platform == PlatformCodes.Trendyol && !TrendyolUserAgentPolicy.IsHeaderSafe(command.UserAgentIdentity!.Trim())) return Invalid<ConnectionView>("userAgentIdentity", UnsendableUserAgentMessage);
        var externalStoreId = platform == PlatformCodes.Shopify ? NormalizeShopifyStore(command.ExternalStoreId) : command.ExternalStoreId.Trim();
        if (platform == PlatformCodes.Shopify && externalStoreId is null) return Invalid<ConnectionView>("externalStoreId", "Shopify mağaza adı kısa ad veya myshopify.com adresi olarak girilmelidir.");
        if (platform == PlatformCodes.Shopify && string.IsNullOrWhiteSpace(command.ShopifyAccessToken)) return Invalid<ConnectionView>("shopifyAccessToken", "Shopify uygulama tokenı zorunludur.");
        if (platform == PlatformCodes.Hepsiburada && string.IsNullOrWhiteSpace(command.HepsiburadaIntegratorUsername)) return Invalid<ConnectionView>("hepsiburadaIntegratorUsername", "Hepsiburada entegratör kullanıcı adı zorunludur.");
        if (platform == PlatformCodes.Hepsiburada && string.IsNullOrWhiteSpace(command.HepsiburadaServiceKey)) return Invalid<ConnectionView>("hepsiburadaServiceKey", "Hepsiburada servis anahtarı zorunludur.");
        if (platform == PlatformCodes.N11 && string.IsNullOrWhiteSpace(command.N11AppKey)) return Invalid<ConnectionView>("n11AppKey", "N11 API anahtarı (App Key) zorunludur.");
        if (platform == PlatformCodes.N11 && string.IsNullOrWhiteSpace(command.N11AppSecret)) return Invalid<ConnectionView>("n11AppSecret", "N11 API şifresi (App Secret) zorunludur.");
        var n11AppKey = platform == PlatformCodes.N11 ? N11CredentialFormat.Normalize(command.N11AppKey) : null;
        var n11AppSecret = platform == PlatformCodes.N11 ? N11CredentialFormat.Normalize(command.N11AppSecret) : null;
        if (platform == PlatformCodes.N11 && n11AppKey is null) return Invalid<ConnectionView>("n11AppKey", N11InvalidCharacters("App Key"));
        if (platform == PlatformCodes.N11 && n11AppSecret is null) return Invalid<ConnectionView>("n11AppSecret", N11InvalidCharacters("App Secret"));
        if (platform == PlatformCodes.Pazarama && string.IsNullOrWhiteSpace(command.PazaramaClientId)) return Invalid<ConnectionView>("pazaramaClientId", "Pazarama Client Id zorunludur.");
        if (platform == PlatformCodes.Pazarama && string.IsNullOrWhiteSpace(command.PazaramaClientSecret)) return Invalid<ConnectionView>("pazaramaClientSecret", "Pazarama Client Secret zorunludur.");
        var pazaramaClientId = platform == PlatformCodes.Pazarama ? N11CredentialFormat.Normalize(command.PazaramaClientId) : null;
        var pazaramaClientSecret = platform == PlatformCodes.Pazarama ? N11CredentialFormat.Normalize(command.PazaramaClientSecret) : null;
        if (platform == PlatformCodes.Pazarama && pazaramaClientId is null) return Invalid<ConnectionView>("pazaramaClientId", PazaramaInvalidCharacters("Client Id"));
        if (platform == PlatformCodes.Pazarama && pazaramaClientSecret is null) return Invalid<ConnectionView>("pazaramaClientSecret", PazaramaInvalidCharacters("Client Secret"));
        // PTT AVM: the Mağaza ID is the connection's store scope; the API user name and password sign every SOAP call.
        if (platform == PlatformCodes.PttAvm && PttAvmStoreId(externalStoreId) is null) return Invalid<ConnectionView>("externalStoreId", PttAvmStoreIdMessage);
        if (platform == PlatformCodes.PttAvm) externalStoreId = PttAvmStoreId(externalStoreId);
        if (platform == PlatformCodes.PttAvm && string.IsNullOrWhiteSpace(command.PttAvmUsername)) return Invalid<ConnectionView>("pttAvmUsername", "PttAVM API Kullanıcı Adı zorunludur.");
        if (platform == PlatformCodes.PttAvm && string.IsNullOrWhiteSpace(command.PttAvmPassword)) return Invalid<ConnectionView>("pttAvmPassword", "PttAVM API Şifresi zorunludur.");
        var pttAvmUsername = platform == PlatformCodes.PttAvm ? N11CredentialFormat.Normalize(command.PttAvmUsername) : null;
        var pttAvmPassword = platform == PlatformCodes.PttAvm ? PttAvmPasswordValue(command.PttAvmPassword) : null;
        if (platform == PlatformCodes.PttAvm && pttAvmUsername is null) return Invalid<ConnectionView>("pttAvmUsername", PttAvmInvalidCharacters("API Kullanıcı Adı"));
        if (platform == PlatformCodes.PttAvm && pttAvmPassword is null) return Invalid<ConnectionView>("pttAvmPassword", PttAvmInvalidCharacters("API Şifresi"));
        if (await db.PlatformConnections.AnyAsync(x => x.TenantId == tenantId && x.Status != "DELETED" && x.PlatformCode == platform
            && x.Environment == environment && x.ExternalStoreId == externalStoreId, cancellationToken)) return ServiceResult<ConnectionView>
            .Fail("CONNECTION_ALREADY_EXISTS", "Bu platform kapsamı ve environment için bağlantı zaten var.", 409);

        var now = timeProvider.GetUtcNow(); var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            PublicId = Guid.NewGuid(),
            TenantId = tenantId,
            PlatformCode = platform,
            Environment = environment,
            DisplayName = command.DisplayName.Trim(),
            ExternalStoreId = externalStoreId!,
            ApiVersion = platform == PlatformCodes.Trendyol ? "V2" : platform == PlatformCodes.Shopify ? "2026-10" : platform == PlatformCodes.Hepsiburada ? "V1.0" : platform is PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm
                ? "V1" : "1.0.0",
            Status = "DRAFT",
            SettingsJson = platform == PlatformCodes.Trendyol ? JsonSerializer.Serialize(new ConnectionSettings(command.UserAgentIdentity!.Trim(), false, true))
                : platform == PlatformCodes.Shopify ? JsonSerializer.Serialize(new ShopifyConnectionSettings(false, true)) : platform == PlatformCodes.Hepsiburada
                ? JsonSerializer.Serialize(new HepsiburadaConnectionSettings(false, true)) : platform == PlatformCodes.N11
                ? JsonSerializer.Serialize(new N11ConnectionSettings(false)) : platform == PlatformCodes.Pazarama
                ? JsonSerializer.Serialize(new PazaramaConnectionSettings(false)) : platform == PlatformCodes.PttAvm
                ? JsonSerializer.Serialize(new PttAvmConnectionSettings(false))
                : JsonSerializer.Serialize(new TrendyolEFaturamConnectionSettings(false)),
            Version = 1
        };
        db.PlatformConnections.Add(connection);
        var capabilities = CapabilityCodesFor(platform);
        db.PlatformCapabilities.AddRange(capabilities.Select(code => new PlatformCapability
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connection.Id,
            Code = code,
            SupportLevel = CapabilitySupportLevel.Unknown,
            ApiVersion = connection.ApiVersion,
            Environment = environment,
            StoreScope = connection.ExternalStoreId,
            EvidenceNote = platform == PlatformCodes.Shopify ? "Shopify canlı bağlantı doğrulaması bekleniyor." : platform == PlatformCodes.N11
                ? "N11 canlı mağaza doğrulaması bekleniyor." : platform == PlatformCodes.Pazarama ? "Pazarama canlı mağaza doğrulaması bekleniyor."
                : platform == PlatformCodes.PttAvm ? "PttAVM canlı mağaza doğrulaması bekleniyor." : "Stage/SIT kanıtı bekleniyor.",
            Version = 1
        }));
        if (platform == PlatformCodes.Shopify)
        {
            var accessToken = command.ShopifyAccessToken!.Trim();
            db.PlatformCredentials.Add(new PlatformCredential
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connection.Id,
                CredentialType = "SHOPIFY_ACCESS_TOKEN",
                ProtectedPayload = BoundSecret.ProtectForConnection(_credentialProtector, tenantId, connection.Id, JsonSerializer.Serialize(new ShopifyCredentialPayload(accessToken))),
                MaskedHint = Mask(accessToken),
                CreatedAt = now,
                Version = 1
            });
        }
        else if (platform == PlatformCodes.Hepsiburada)
        {
            db.PlatformCredentials.Add(new PlatformCredential
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connection.Id,
                CredentialType = "BASIC",
                ProtectedPayload = BoundSecret.ProtectForConnection(_credentialProtector, tenantId, connection.Id, JsonSerializer.Serialize(new CredentialPayload(command.HepsiburadaIntegratorUsername!.Trim(), command.HepsiburadaServiceKey!))),
                MaskedHint = Mask(externalStoreId!),
                CreatedAt = now,
                Version = 1
            });
        }
        else if (platform == PlatformCodes.N11)
        {
            var appKey = n11AppKey!;
            db.PlatformCredentials.Add(new PlatformCredential
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connection.Id,
                CredentialType = "APP_KEY_SECRET",
                ProtectedPayload = BoundSecret.ProtectForConnection(_credentialProtector, tenantId, connection.Id, JsonSerializer.Serialize(new CredentialPayload(appKey, n11AppSecret!))),
                MaskedHint = Mask(appKey),
                CreatedAt = now,
                Version = 1
            });
        }
        else if (platform == PlatformCodes.Pazarama)
        {
            var clientId = pazaramaClientId!;
            db.PlatformCredentials.Add(new PlatformCredential
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connection.Id,
                CredentialType = "CLIENT_CREDENTIALS",
                ProtectedPayload = BoundSecret.ProtectForConnection(_credentialProtector, tenantId, connection.Id, JsonSerializer.Serialize(new CredentialPayload(clientId, pazaramaClientSecret!))),
                MaskedHint = Mask(clientId),
                CreatedAt = now,
                Version = 1
            });
        }
        else if (platform == PlatformCodes.PttAvm)
        {
            var username = pttAvmUsername!;
            db.PlatformCredentials.Add(new PlatformCredential
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connection.Id,
                CredentialType = "USERNAME_PASSWORD",
                ProtectedPayload = BoundSecret.ProtectForConnection(_credentialProtector, tenantId, connection.Id, JsonSerializer.Serialize(new PttAvmCredentialPayload(username, pttAvmPassword!))),
                MaskedHint = Mask(username),
                CreatedAt = now,
                Version = 1
            });
        }
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<ConnectionView>.Ok(Map(connection, platform is PlatformCodes.Shopify or PlatformCodes.Hepsiburada or PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm));
    }

    public async Task<ServiceResult<ConnectionView>> GetAsync(Guid tenantId, Guid id, CancellationToken cancellationToken)
    {
        var connection = await Find(tenantId, id, cancellationToken);
        if (connection is null) return NotFound<ConnectionView>();
        var errorTimes = await LastErrorTimesAsync(tenantId, [connection], cancellationToken);
        return ServiceResult<ConnectionView>.Ok(Map(connection, await HasCredential(tenantId, id, cancellationToken)) with { LastErrorAt = errorTimes.GetValueOrDefault(id) });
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
        if (requestedStoreId is not null && !string.Equals(connection.ExternalStoreId, requestedStoreId, StringComparison.Ordinal))
            return ScopeImmutable("externalStoreId");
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
        if (!elevated && ConnectionSettingsChangePolicy.TouchesProtectedSettings(command, currentExternalWrites, invoiceCreationEnabled))
            return ServiceResult<ConnectionView>.Fail("PERMISSION_DENIED", "Dış yazma ve fatura oluşturma ayarlarını yalnız sahip veya yönetici değiştirebilir.", 403);
        var requestedUserAgent = string.IsNullOrWhiteSpace(command.UserAgentIdentity) ? null : command.UserAgentIdentity.Trim();
        if (connection.PlatformCode == PlatformCodes.Trendyol && requestedUserAgent is not null && !TrendyolUserAgentPolicy.IsHeaderSafe(requestedUserAgent))
            return Invalid<ConnectionView>("userAgentIdentity", UnsendableUserAgentMessage);
        var externalWritesRequested = (command.ExternalWritesEnabled ?? currentExternalWrites)
            && (currentSettings is not null || hepsiburadaSettings is not null || shopifySettings is not null || efaturamSettings is not null || n11Settings is not null || pazaramaSettings is not null || pttAvmSettings is not null);
        if (command.ExternalWritesEnabled == true && !configuration.GetValue<bool>("FeatureFlags:ExternalWrites"))
            return ServiceResult<ConnectionView>.Fail("EXTERNAL_WRITES_DISABLED", "Global dış yazma anahtarı kapalı olduğu için dış yazma açılamaz.", 422);
        var requestedExternalWrites = externalWritesRequested && configuration.GetValue<bool>("FeatureFlags:ExternalWrites");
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
            if (!await HasVerifiedWriteEvidenceAsync(connection, cancellationToken,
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
        var userAgentChanged = currentSettings is not null && requestedUserAgent is not null && !string.Equals(currentSettings.UserAgentIdentity, requestedUserAgent, StringComparison.Ordinal);
        connection.DisplayName = command.DisplayName.Trim();
        if (connection.PlatformCode == PlatformCodes.Trendyol)
        {
            var current = currentSettings ?? new ConnectionSettings("", false, invoiceCreationEnabled);
            connection.SettingsJson = JsonSerializer.Serialize(new ConnectionSettings(requestedUserAgent ?? current.UserAgentIdentity, requestedExternalWrites, command.InvoiceCreationEnabled ?? invoiceCreationEnabled));
        }
        else if (connection.PlatformCode == "TRENDYOL_EFATURAM")
            connection.SettingsJson = JsonSerializer.Serialize(new TrendyolEFaturamConnectionSettings(requestedExternalWrites));
        else if (connection.PlatformCode == PlatformCodes.Hepsiburada)
            connection.SettingsJson = JsonSerializer.Serialize(new HepsiburadaConnectionSettings(requestedExternalWrites, command.InvoiceCreationEnabled ?? invoiceCreationEnabled));
        else if (connection.PlatformCode == PlatformCodes.N11)
        {
            var current = n11Settings!;
            connection.SettingsJson = JsonSerializer.Serialize(current with
            {
                ExternalWritesEnabled = requestedExternalWrites,
                InvoiceCreationEnabled = command.InvoiceCreationEnabled ?? current.InvoiceCreationEnabled,
                N11ShipmentTemplate = command.N11ShipmentTemplate is null ? current.N11ShipmentTemplate : string.IsNullOrWhiteSpace(command.N11ShipmentTemplate) ? null : command.N11ShipmentTemplate.Trim(),
                N11PreparingDay = command.N11PreparingDay ?? current.N11PreparingDay
            });
        }
        else if (connection.PlatformCode == PlatformCodes.Pazarama)
            connection.SettingsJson = JsonSerializer.Serialize(pazaramaSettings! with { ExternalWritesEnabled = requestedExternalWrites, InvoiceCreationEnabled = command.InvoiceCreationEnabled ?? pazaramaSettings.InvoiceCreationEnabled });
        else if (connection.PlatformCode == PlatformCodes.PttAvm)
            connection.SettingsJson = JsonSerializer.Serialize(pttAvmSettings! with { ExternalWritesEnabled = requestedExternalWrites, InvoiceCreationEnabled = command.InvoiceCreationEnabled ?? pttAvmSettings.InvoiceCreationEnabled });
        else if (connection.PlatformCode == PlatformCodes.Shopify)
            connection.SettingsJson = JsonSerializer.Serialize(new ShopifyConnectionSettings(requestedExternalWrites, command.InvoiceCreationEnabled ?? invoiceCreationEnabled));
        else
            connection.SettingsJson = JsonSerializer.Serialize(new ShopifyConnectionSettings(requestedExternalWrites, command.InvoiceCreationEnabled ?? invoiceCreationEnabled));

        if (userAgentChanged)
        {
            connection.LastTestedAt = null;
            connection.LastSuccessAt = null;
            connection.LastErrorCode = null;
            connection.LastErrorClass = null;
            connection.Status = "DRAFT";
            foreach (var capability in await db.PlatformCapabilities.Where(x => x.TenantId == tenantId && x.ConnectionId == id).ToListAsync(cancellationToken))
            {
                capability.SupportLevel = CapabilitySupportLevel.Unknown;
                capability.SourceUrl = null;
                capability.SourceVersion = null;
                capability.RequiredScope = null;
                capability.ConstraintsJson = null;
                capability.EvidenceNote = "User-Agent değişti; yeniden bağlantı testi gerekiyor.";
                capability.FixtureChecksum = null;
                capability.VerifiedAt = null;
                capability.BumpVersion();
            }
        }

        if ((connection.PlatformCode is PlatformCodes.Trendyol or PlatformCodes.Hepsiburada or PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm) && currentExternalWrites && !requestedExternalWrites)
            await DisableExternalWriteAutomationAsync(tenantId, id, cancellationToken);
        // B: switching the master on never sends what changed while it was off.
        if ((connection.PlatformCode is PlatformCodes.Trendyol or PlatformCodes.Hepsiburada or PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm or PlatformCodes.Shopify) && requestedExternalWrites && !currentExternalWrites)
            await AutomaticPriceStockWrites.MarkCurrentValuesSentAsync(db, tenantId, id, connection.PlatformCode, cancellationToken);

        connection.BumpVersion();
        await db.SaveChangesAsync(cancellationToken); return ServiceResult<ConnectionView>.Ok(Map(connection, await HasCredential(tenantId, id, cancellationToken)));
    }

    public async Task<ServiceResult<ConnectionView>> RotateCredentialAsync(Guid tenantId, Guid id, long expectedVersion, CredentialCommand command, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id && x.Status != "DELETED"
            && (x.PlatformCode == PlatformCodes.Trendyol || x.PlatformCode == "TRENDYOL_EFATURAM" || x.PlatformCode == PlatformCodes.Shopify
                || x.PlatformCode == PlatformCodes.Hepsiburada || x.PlatformCode == PlatformCodes.N11 || x.PlatformCode == PlatformCodes.Pazarama || x.PlatformCode == PlatformCodes.PttAvm),
            cancellationToken);
        if (connection is null) return NotFound<ConnectionView>();
        if (!ActiveIntegrationScope.Contains(connection.PlatformCode)) return Deferred<ConnectionView>();
        if (connection.Version != expectedVersion) return Precondition<ConnectionView>(connection.Version);
        if (connection.PlatformCode == PlatformCodes.Trendyol && (string.IsNullOrWhiteSpace(command.ApiKey) || string.IsNullOrWhiteSpace(command.ApiSecret))) return Invalid<ConnectionView>("credential",
            "Trendyol API kimliği ve gizli anahtarı zorunludur.");
        var hepsiburadaIntegratorUsername = command.HepsiburadaIntegratorUsername ?? command.ApiKey;
        var hepsiburadaServiceKey = command.HepsiburadaServiceKey ?? command.ApiSecret;
        if (connection.PlatformCode == PlatformCodes.Hepsiburada && string.IsNullOrWhiteSpace(hepsiburadaIntegratorUsername)) return Invalid<ConnectionView>("hepsiburadaIntegratorUsername", "Hepsiburada entegratör kullanıcı adı zorunludur.");
        if (connection.PlatformCode == PlatformCodes.Hepsiburada && string.IsNullOrWhiteSpace(hepsiburadaServiceKey)) return Invalid<ConnectionView>("hepsiburadaServiceKey", "Hepsiburada servis anahtarı zorunludur.");
        if (connection.PlatformCode == PlatformCodes.Shopify && string.IsNullOrWhiteSpace(command.ShopifyAccessToken)) return Invalid<ConnectionView>("shopifyAccessToken", "Shopify uygulama tokenı zorunludur.");
        if (connection.PlatformCode == PlatformCodes.N11
            && (string.IsNullOrWhiteSpace(command.ApiKey)
                || string.IsNullOrWhiteSpace(command.ApiSecret))) return Invalid<ConnectionView>("credential",
            "N11 API anahtarı (App Key) ve şifresi (App Secret) zorunludur.");
        var n11RotatedKey = connection.PlatformCode == PlatformCodes.N11 ? N11CredentialFormat.Normalize(command.ApiKey) : null;
        var n11RotatedSecret = connection.PlatformCode == PlatformCodes.N11 ? N11CredentialFormat.Normalize(command.ApiSecret) : null;
        if (connection.PlatformCode == PlatformCodes.N11 && n11RotatedKey is null) return Invalid<ConnectionView>("apiKey", N11InvalidCharacters("App Key"));
        if (connection.PlatformCode == PlatformCodes.N11 && n11RotatedSecret is null) return Invalid<ConnectionView>("apiSecret", N11InvalidCharacters("App Secret"));
        if (connection.PlatformCode == PlatformCodes.Pazarama && (string.IsNullOrWhiteSpace(command.ApiKey) || string.IsNullOrWhiteSpace(command.ApiSecret))) return Invalid<ConnectionView>("credential",
            "Pazarama Client Id ve Client Secret zorunludur.");
        var pazaramaRotatedId = connection.PlatformCode == PlatformCodes.Pazarama ? N11CredentialFormat.Normalize(command.ApiKey) : null;
        var pazaramaRotatedSecret = connection.PlatformCode == PlatformCodes.Pazarama ? N11CredentialFormat.Normalize(command.ApiSecret) : null;
        if (connection.PlatformCode == PlatformCodes.Pazarama && pazaramaRotatedId is null) return Invalid<ConnectionView>("apiKey", PazaramaInvalidCharacters("Client Id"));
        if (connection.PlatformCode == PlatformCodes.Pazarama && pazaramaRotatedSecret is null) return Invalid<ConnectionView>("apiSecret", PazaramaInvalidCharacters("Client Secret"));
        // PTT AVM: the API user name comes as PttAvmUsername (or ApiKey), the API password as PttAvmPassword (or ApiSecret).
        var pttAvmRotatedUsernameInput = command.PttAvmUsername ?? command.ApiKey;
        var pttAvmRotatedPasswordInput = command.PttAvmPassword ?? command.ApiSecret;
        if (connection.PlatformCode == PlatformCodes.PttAvm
            && (string.IsNullOrWhiteSpace(pttAvmRotatedUsernameInput)
                || string.IsNullOrWhiteSpace(pttAvmRotatedPasswordInput))) return Invalid<ConnectionView>("credential",
            "PttAVM API Kullanıcı Adı ve API Şifresi zorunludur.");
        var pttAvmRotatedUsername = connection.PlatformCode == PlatformCodes.PttAvm ? N11CredentialFormat.Normalize(pttAvmRotatedUsernameInput) : null;
        var pttAvmRotatedPassword = connection.PlatformCode == PlatformCodes.PttAvm ? PttAvmPasswordValue(pttAvmRotatedPasswordInput) : null;
        if (connection.PlatformCode == PlatformCodes.PttAvm && pttAvmRotatedUsername is null) return Invalid<ConnectionView>("pttAvmUsername", PttAvmInvalidCharacters("API Kullanıcı Adı"));
        if (connection.PlatformCode == PlatformCodes.PttAvm && pttAvmRotatedPassword is null) return Invalid<ConnectionView>("pttAvmPassword", PttAvmInvalidCharacters("API Şifresi"));
        TrendyolEFaturamCredentialPayload? efaturamCredential = null;
        if (connection.PlatformCode == "TRENDYOL_EFATURAM")
        {
            if (string.IsNullOrWhiteSpace(command.Email) || string.IsNullOrWhiteSpace(command.Password))
                return Invalid<ConnectionView>("credential", "E-Faturam hesabı için e-posta ve parola zorunludur.");
            efaturamCredential = new(command.Email.Trim(), command.Password);
        }
        // The replaced key is deleted with the save that stores the new one: nothing reads an old key (owner, 12 Nov 2026).
        var now = timeProvider.GetUtcNow(); db.PlatformCredentials.RemoveRange(await db.PlatformCredentials.Where(x => x.TenantId == tenantId && x.ConnectionId == id).ToListAsync(cancellationToken));
        var payload = connection.PlatformCode switch
        {
            PlatformCodes.Trendyol => JsonSerializer.Serialize(new CredentialPayload(command.ApiKey!, command.ApiSecret!)),
            PlatformCodes.Hepsiburada => JsonSerializer.Serialize(new CredentialPayload(hepsiburadaIntegratorUsername!.Trim(), hepsiburadaServiceKey!)),
            PlatformCodes.Shopify => JsonSerializer.Serialize(new ShopifyCredentialPayload(command.ShopifyAccessToken!.Trim())),
            PlatformCodes.N11 => JsonSerializer.Serialize(new CredentialPayload(n11RotatedKey!, n11RotatedSecret!)),
            PlatformCodes.Pazarama => JsonSerializer.Serialize(new CredentialPayload(pazaramaRotatedId!, pazaramaRotatedSecret!)),
            PlatformCodes.PttAvm => JsonSerializer.Serialize(new PttAvmCredentialPayload(pttAvmRotatedUsername!, pttAvmRotatedPassword!)),
            _ => JsonSerializer.Serialize(efaturamCredential!)
        };
        var hint = connection.PlatformCode switch
        {
            PlatformCodes.Trendyol => Mask(command.ApiKey!),
            PlatformCodes.Hepsiburada => Mask(connection.ExternalStoreId.Trim()),
            PlatformCodes.Shopify => Mask(command.ShopifyAccessToken!.Trim()),
            PlatformCodes.N11 => Mask(n11RotatedKey!),
            PlatformCodes.Pazarama => Mask(pazaramaRotatedId!),
            PlatformCodes.PttAvm => Mask(pttAvmRotatedUsername!),
            _ => MaskEmail(efaturamCredential!.Email!)
        };
        var credentialType = connection.PlatformCode is PlatformCodes.Trendyol or PlatformCodes.Hepsiburada ? "BASIC" : connection.PlatformCode == PlatformCodes.Shopify
            ? "SHOPIFY_ACCESS_TOKEN" : connection.PlatformCode == PlatformCodes.N11 ? "APP_KEY_SECRET" : connection.PlatformCode == PlatformCodes.Pazarama
            ? "CLIENT_CREDENTIALS" : connection.PlatformCode == PlatformCodes.PttAvm ? "USERNAME_PASSWORD" : "EMAIL_PASSWORD";
        db.PlatformCredentials.Add(new PlatformCredential
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = id,
            CredentialType = credentialType,
            ProtectedPayload = BoundSecret.ProtectForConnection(_credentialProtector, tenantId, id, payload),
            MaskedHint = hint,
            CreatedAt = now,
            Version = 1
        });
        if (connection.PlatformCode == "TRENDYOL_EFATURAM")
            connection.SettingsJson = JsonSerializer.Serialize(new TrendyolEFaturamConnectionSettings(ReadEfaturamSettings(connection).ExternalWritesEnabled));
        else if (connection.PlatformCode == PlatformCodes.Shopify)
            connection.SettingsJson = JsonSerializer.Serialize(new ShopifyConnectionSettings(ReadShopifySettings(connection).ExternalWritesEnabled, MarketplaceInvoiceCreationPolicy.IsEnabled(connection.PlatformCode, connection.SettingsJson)));
        else if (connection.PlatformCode == PlatformCodes.Hepsiburada)
            connection.SettingsJson = JsonSerializer.Serialize(ReadHepsiburadaSettings(connection));
        // A connection the owner switched off (or whose data is hidden) stays so: new keys never switch a store on.
        connection.LastTestedAt = null; connection.LastSuccessAt = null; connection.LastErrorCode = null; connection.LastErrorClass = null; if (connection.Status is not ("DISABLED" or "HIDDEN")) connection.Status = "DRAFT"; connection.BumpVersion();
        foreach (var capability in await db.PlatformCapabilities.Where(x => x.TenantId == tenantId && x.ConnectionId == id)
            .ToListAsync(cancellationToken))
        {
            capability.SupportLevel = CapabilitySupportLevel.Unknown;
            capability.VerifiedAt = null; capability.EvidenceNote = "Credential rotasyonu sonrası yeniden doğrulama gerekiyor.";
            capability.BumpVersion();
        }
        await db.SaveChangesAsync(cancellationToken); return ServiceResult<ConnectionView>.Ok(Map(connection, true));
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

        var baseDedupPrefix = $"manual-initial-sync:{id:N}:";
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

        var includeHepsiburadaCatalog = connection.PlatformCode != PlatformCodes.Hepsiburada
            || ShouldBootstrapHepsiburadaCatalogReferences(connection.Environment, configuration[$"{HepsiburadaOptions.SectionName}:ProductionCatalogBaseAddress"]);
        var plan = CreateInitialDataSyncPlan(connection.PlatformCode, id, includeHepsiburadaCatalog);
        if (plan.Count == 0) return ServiceResult<Guid>.Fail("INITIAL_SYNC_UNSUPPORTED", "Bu platform için ilk veri çekimi tanımlı değil.", 422);

        var runCorrelationId = $"{correlationId}:manual-initial-sync:{id:N}:{idempotencyKey}";
        foreach (var item in plan)
            AddBootstrapJob(tenantId, id, item.JobType, $"{runPrefix}{item.KeySuffix}", item.PayloadJson, runCorrelationId);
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
        var queueActivationBootstrap = false;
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
            // Re-activation after data was hidden or purged must always rebuild the
            // marketplace snapshot. Checking for remaining rows is not reliable:
            // reference snapshots can survive an operational data reset while the
            // connection is still missing orders/products/returns.
            queueActivationBootstrap = connection.PlatformCode is PlatformCodes.Trendyol or PlatformCodes.Shopify or PlatformCodes.Hepsiburada or PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm
                && connection.Status is not ("ACTIVE" or "VERIFIED");
            connection.Status = "ACTIVE";
        }
        else
        {
            if (connection.Status != "DISABLED") connection.DisabledAt = timeProvider.GetUtcNow();
            connection.Status = "DISABLED";
        }
        if (connection.PlatformCode == "TRENDYOL_EFATURAM")
            connection.SettingsJson = JsonSerializer.Serialize(new TrendyolEFaturamConnectionSettings(ReadEfaturamSettings(connection).ExternalWritesEnabled));
        else if (connection.PlatformCode == PlatformCodes.Shopify)
            connection.SettingsJson = JsonSerializer.Serialize(new ShopifyConnectionSettings(ReadShopifySettings(connection).ExternalWritesEnabled, MarketplaceInvoiceCreationPolicy.IsEnabled(connection.PlatformCode, connection.SettingsJson)));
        else if (connection.PlatformCode == PlatformCodes.Hepsiburada)
            connection.SettingsJson = JsonSerializer.Serialize(ReadHepsiburadaSettings(connection));
        connection.BumpVersion();
        if (queueActivationBootstrap)
        {
            await CancelScheduledSyncsAsync(tenantId, id, cancellationToken);
            await QueueActivationBootstrapAsync(tenantId, connection, cancellationToken);
        }
        await db.SaveChangesAsync(cancellationToken);
        var webhookNotice = await ConnectionWebhookAsync(connection, active, cancellationToken);
        return ServiceResult<ConnectionView>.Ok(Map(connection, await HasCredential(tenantId, id, cancellationToken)) with { WebhookNotice = webhookNotice });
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
                ? "Webhook yeniden açılamadı. Webhook bölümünden Webhook'u Aç'a basın; panel saatte bir yeniden dener."
                : "Webhook kapatılamadı. Webhook bölümünden Webhook'u Kapat'a basın; panel saatte bir yeniden dener.";
        }
    }

    public async Task<ServiceResult<IReadOnlyList<CapabilityView>>> CapabilitiesAsync(Guid tenantId, Guid id, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id && x.Status != "DELETED"
            && (x.PlatformCode == PlatformCodes.Trendyol || x.PlatformCode == "TRENDYOL_EFATURAM" || x.PlatformCode == PlatformCodes.Shopify
                || x.PlatformCode == PlatformCodes.Hepsiburada || x.PlatformCode == PlatformCodes.N11 || x.PlatformCode == PlatformCodes.Pazarama || x.PlatformCode == PlatformCodes.PttAvm),
            cancellationToken);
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

    public async Task<ServiceResult<IReadOnlyList<SyncPolicyView>>> SyncPoliciesAsync(Guid tenantId, Guid id, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id && x.Status != "DELETED"
                && (x.PlatformCode == PlatformCodes.Trendyol || x.PlatformCode == PlatformCodes.Shopify || x.PlatformCode == PlatformCodes.Hepsiburada || x.PlatformCode == PlatformCodes.N11
                    || x.PlatformCode == PlatformCodes.Pazarama || x.PlatformCode == PlatformCodes.PttAvm),
                cancellationToken);
        if (connection is null) return NotFound<IReadOnlyList<SyncPolicyView>>();
        var externalWritesEnabled = WritesEnabled(connection.SettingsJson);
        var policies = await db.ConnectionSyncPolicies.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == id && x.ResourceType != "PRODUCTS" && x.ResourceType != "PRODUCT_WRITE"
                && x.ResourceType != "PRICE_STOCK_WRITE")
            .OrderBy(x => x.ResourceType).ToListAsync(cancellationToken);
        var cursors = await db.SyncCursors.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == id).ToListAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var openJobStatuses = new[] { JobStatus.Pending, JobStatus.Leased, JobStatus.RetryScheduled, JobStatus.Blocked };
        var connectionBacklog = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == id && openJobStatuses.Contains(x.Status))
            .GroupBy(job => new { job.TenantId, job.ConnectionId })
            .Select(group => new
            {
                Count = group.Count(),
                OldestCreatedAt = group.Min(job => job.CreatedAt)
            })
            .SingleOrDefaultAsync(cancellationToken);
        var manualReviewCount = await db.IntegrationJobs.AsNoTracking()
            .CountAsync(x => x.TenantId == tenantId && x.ConnectionId == id && x.Status == JobStatus.ManualReview, cancellationToken);
        var deadJobCutoff = now.AddHours(-24);
        var deadJobCount24h = await db.IntegrationJobs.AsNoTracking()
            .CountAsync(x => x.TenantId == tenantId && x.ConnectionId == id && x.Status == JobStatus.Dead && x.CompletedAt >= deadJobCutoff, cancellationToken);
        var delayedAfter = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("MarketplaceSync:Health:DelayedAfterSeconds", 120), 30, 86_400));
        var degradedAfter = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("MarketplaceSync:Health:DegradedAfterSeconds", 300), (int)delayedAfter.TotalSeconds + 1, 172_800));
        var offlineAfter = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("MarketplaceSync:Health:OfflineAfterSeconds", 900), (int)degradedAfter.TotalSeconds + 1, 604_800));
        var cursorStalledAfter = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("MarketplaceSync:Health:CursorStalledAfterSeconds", 900), 60, 604_800));
        var recoveryGapWarning = TimeSpan.FromDays(Math.Clamp(configuration.GetValue("MarketplaceSync:Health:RecoveryGapWarningDays", 70), 1, 90));
        var recoveryGapCritical = TimeSpan.FromDays(Math.Clamp(configuration.GetValue("MarketplaceSync:Health:RecoveryGapCriticalDays", 80), (int)recoveryGapWarning.TotalDays + 1, 120));
        // With healthy notifications the scheduler polls orders less often; health is judged by that cadence.
        var webhookHealthy = await ScheduledJobProducer.WebhookHealthyAsync(db, tenantId, id, now, cancellationToken);
        var inputs = await CadenceInputsAsync(tenantId, id, connection.PlatformCode, connection.SettingsJson, policies.Select(x => x.ResourceType).ToArray(), webhookHealthy, cancellationToken);
        // Pazarama's, PTT AVM's and Shopify's open-order status scan is queued only while a package is open
        // (ScheduledJobProducer.LifecycleFollowsOpenPackagesOnly): with none open it waits, it is not late (live 2 Dec 2026:
        // Pazarama's showed "Güncelleme gecikti" for 13 days after its last package was delivered).
        var lifecycleWaitsForPackages = ScheduledJobProducer.LifecycleFollowsOpenPackagesOnly(MarketplaceJobTypes.ForPlatform(connection.PlatformCode, MarketplaceJobTypes.OrderStatusSync))
            && policies.Any(x => x.ResourceType == "ORDER_LIFECYCLE" && x.Enabled)
            && !await ScheduledJobProducer.OpenPackagesExistAsync(db, tenantId, id, cancellationToken);
        var retiredStockOn = policies.Any(x => x.Enabled && ScheduledJobProducer.IsRetiredStockPolicy(x.ResourceType));
        var referenceResources = ScheduledJobProducer.ScheduledReferenceResources(connection.PlatformCode);
        var coverageInputs = new CoverageInputs(
            connection.PlatformCode == PlatformCodes.Trendyol && policies.Any(x => x.ResourceType == "FINANCE")
                ? await db.MarketplaceFinanceSyncStates.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == id, cancellationToken)
                : null,
            policies.Any(x => x.ResourceType == "REFERENCE_DATA")
                ? await db.ReferenceSnapshots.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && x.ConnectionId == id && referenceResources.Contains(x.ResourceType) && x.ScopeExternalId == "" && x.IsCurrent)
                    .GroupBy(x => x.ResourceType)
                    .Select(group => new { ResourceType = group.Key, FetchedAt = group.Max(x => x.FetchedAt) })
                    .ToDictionaryAsync(x => x.ResourceType, x => x.FetchedAt, cancellationToken)
                : new Dictionary<string, DateTimeOffset>());
        var rows = policies.Select(x =>
        {
            var cursor = PolicyCursor(x.ResourceType, cursors);
            // The interval the scheduler keeps this pass, worked out as ScheduledJobProducer does.
            var cadence = CadenceView(x, connection.PlatformCode, connection.Environment, inputs, now);
            // Health keeps judging by the interval without the test-environment floor, as it did before.
            var intervalSeconds = cadence is null ? x.IntervalSeconds
                : SyncCadencePolicy.EffectiveSeconds(connection.PlatformCode, x.ResourceType, null, x.IntervalSeconds, x.IdleBackoffEnabled,
                    x.IdleIntervalSeconds, inputs.WebhookHealthy, inputs.LastQuestionAt, now, inputs.HasOpenReturns, inputs.LastNewReturnAt);
            // Health allows for the longest interval a question or return read can stretch to, not this pass's step.
            if (x.IdleBackoffEnabled && x.ResourceType is "QUESTIONS" or "RETURNS")
                intervalSeconds = Math.Max(intervalSeconds, SyncCadencePolicy.IdleSeconds(connection.PlatformCode, x.ResourceType, intervalSeconds, x.IdleIntervalSeconds));
            var expectedCadence = TimeSpan.FromSeconds(Math.Max(0, intervalSeconds) + Math.Max(0, x.JitterSeconds));
            var health = MarketplaceSyncHealthPolicy.Classify(
                cursor?.LastSuccessAt,
                now,
                delayedAfter,
                degradedAfter,
                offlineAfter,
                cursor?.ConsecutiveFailureCount ?? 0,
                cursor?.LastFailedCount ?? 0,
                expectedCadence,
                Coverage(x.ResourceType, connection.PlatformCode, cursor, cursors, coverageInputs, expectedCadence, Math.Max(0, intervalSeconds))).ToString().ToUpperInvariant();
            // A write policy is a permission switch, not a scheduled read: it has no cursor to judge.
            if (MarketplaceExternalWritePolicies.IsPermissionPolicy(x.ResourceType)) health = "PERMISSION";
            else if (inputs.StockReconcileHeld && ScheduledJobProducer.IsStockReconcilePolicy(x.ResourceType)) health = "PAUSED_WRITES_OFF";
            // The open-return scan is not queued while no claim is open (ScheduledJobProducer): held, not late.
            else if (x.ResourceType == "RETURN_LIFECYCLE" && x.Enabled && !inputs.HasOpenReturns && (cursor?.ConsecutiveFailureCount ?? 0) == 0) health = "PAUSED_NO_OPEN_RETURNS";
            else if (x.ResourceType == "ORDER_LIFECYCLE" && lifecycleWaitsForPackages && (cursor?.ConsecutiveFailureCount ?? 0) == 0) health = "PAUSED_NO_OPEN_PACKAGES";
            var cursorProgress = MarketplaceCursorProgressPolicy.Classify(
                cursor?.LastSuccessAt,
                cursor?.LastCursorAdvancedAt,
                cursor?.CursorStagnantSince,
                cursor?.LastReceivedCount ?? 0,
                now,
                expectedCadence,
                cursorStalledAfter).ToString().ToUpperInvariant();
            var gap = MarketplaceSyncHealthPolicy.RecoveryGap(cursor?.LastModifiedWatermark, now, recoveryGapWarning, recoveryGapCritical);
            var requiresExternalWrites = MarketplaceSyncPolicyRules.RequiresExternalWrites(x.ResourceType);
            // The stock retry row shows what the scheduler runs: on while a retired row stands in for it (StockRetryEnabled).
            var enabled = x.ResourceType == ScheduledJobProducer.StockRetryPolicy ? ScheduledJobProducer.StockRetryEnabled(x.Enabled, x.UserDefined, retiredStockOn) : x.Enabled;
            var effectiveEnabled = enabled && (!requiresExternalWrites || externalWritesEnabled);
            return new SyncPolicyView(x.Id, x.ResourceType, x.IntervalSeconds, x.OverlapSeconds, x.JitterSeconds, effectiveEnabled, x.Version,
                cursor?.LastSuccessAt, cursor?.LastModifiedWatermark, health, cursor?.LastAttemptAt, cursor?.ConsecutiveFailureCount ?? 0,
                cursor?.LastRequestCount ?? 0, cursor?.LastReceivedCount ?? 0, cursor?.LastChangedCount ?? 0, cursor?.LastInsertedCount ?? 0,
                cursor?.LastUpdatedCount ?? 0, cursor?.LastSkippedCount ?? 0, cursor?.LastFailedCount ?? 0, cursor?.LastRetryCount ?? 0,
                cursor?.LastRateLimitCount ?? 0, gap.Status, gap.Days, requiresExternalWrites, cursor?.LastDurationMs, connectionBacklog?.Count ?? 0,
                connectionBacklog?.OldestCreatedAt, manualReviewCount, deadJobCount24h, cursor?.LastCursorAdvancedAt, cursor?.CursorStagnantSince,
                cursorProgress, cadence);
        }).ToList();
        return ServiceResult<IReadOnlyList<SyncPolicyView>>.Ok(rows);
    }

    public async Task<ServiceResult<SyncPolicyView>> UpsertSyncPolicyAsync(Guid tenantId, Guid id, string resourceType, long? expectedVersion,
        UpdateSyncPolicyCommand command, CancellationToken cancellationToken, bool elevated = true, Guid? actorUserId = null)
    {
        var staged = await StageSyncPolicyAsync(tenantId, id, resourceType, expectedVersion, command, cancellationToken, elevated);
        if (staged.Error is { } error) return new(null, error);
        var (policy, connection, switchedOn, _) = staged.Value!;
        // B: an automatic price or stock write switched on never sends what changed while it was off; every offer of
        // the connection counts as sent at its current values, committed with the switch.
        await AutomaticPriceStockWrites.SaveWithBaselineAsync(db, tenantId, id, connection.PlatformCode, switchedOn && AutomaticPriceStockWrites.IsAutomaticWritePolicy(policy.ResourceType), cancellationToken, actorUserId, timeProvider.GetUtcNow());
        return ServiceResult<SyncPolicyView>.Ok(await StagedViewAsync(staged.Value!, cancellationToken));
    }

    // The automatic price/stock pair (or any other set of write switches of one connection) switched together: every
    // If-Match is checked and every policy saved in one transaction, so either all change or none does (18 Nov: two
    // parallel PUTs each took the baseline over the same offers and one failed, leaving the pair half open).
    public async Task<ServiceResult<IReadOnlyList<SyncPolicyView>>> UpdateExternalWriteGroupAsync(Guid tenantId, Guid id, UpdateExternalWriteGroupCommand command, CancellationToken cancellationToken, bool elevated = true, Guid? actorUserId = null)
    {
        var items = command.Policies ?? [];
        var resourceTypes = items.Select(x => x.ResourceType?.Trim().ToUpperInvariant() ?? string.Empty).ToArray();
        if (items.Count == 0 || items.Count > 4 || resourceTypes.Distinct(StringComparer.Ordinal).Count() != resourceTypes.Length || !resourceTypes.All(MarketplaceExternalWritePolicies.IsPermissionPolicy))
            return Invalid<IReadOnlyList<SyncPolicyView>>("policies", "Grup yalnız bu bağlantının dış yazma akışlarını, her birini bir kez içermelidir.");
        if (!elevated)
            return ServiceResult<IReadOnlyList<SyncPolicyView>>.Fail("PERMISSION_DENIED", "Dış yazma akışlarını yalnız sahip veya yönetici değiştirebilir.", 403);
        var staged = new List<StagedSyncPolicy>(items.Count);
        foreach (var (item, resourceType) in items.Zip(resourceTypes))
        {
            // A switch keeps the cadence it has; a group change only turns the flows on or off.
            var current = await db.ConnectionSyncPolicies.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == id && x.ResourceType == resourceType)
                .Select(x => new { x.IntervalSeconds, x.OverlapSeconds, x.JitterSeconds }).SingleOrDefaultAsync(cancellationToken);
            if (current is null) { db.ChangeTracker.Clear(); return NotFound<IReadOnlyList<SyncPolicyView>>(); }
            var result = await StageSyncPolicyAsync(tenantId, id, resourceType, item.Version, new UpdateSyncPolicyCommand(current.IntervalSeconds, current.OverlapSeconds, current.JitterSeconds, command.Enabled), cancellationToken, elevated);
            if (result.Error is { } error) { db.ChangeTracker.Clear(); return new(null, error); }
            staged.Add(result.Value!);
        }
        var connection = staged[0].Connection;
        await AutomaticPriceStockWrites.SaveWithBaselineAsync(db, tenantId, id, connection.PlatformCode,
            staged.Any(x => x.SwitchedOn && AutomaticPriceStockWrites.IsAutomaticWritePolicy(x.Policy.ResourceType)), cancellationToken, actorUserId,
            timeProvider.GetUtcNow());
        var views = new List<SyncPolicyView>(staged.Count);
        foreach (var value in staged) views.Add(await StagedViewAsync(value, cancellationToken));
        return ServiceResult<IReadOnlyList<SyncPolicyView>>.Ok(views);
    }

    private sealed record StagedSyncPolicy(ConnectionSyncPolicy Policy, PlatformConnection Connection, bool SwitchedOn, string? IdleKind);

    private async Task<SyncPolicyView> StagedViewAsync(StagedSyncPolicy staged, CancellationToken cancellationToken)
    {
        var (policy, connection, _, idleKind) = staged;
        var now = timeProvider.GetUtcNow();
        var webhookHealthy = idleKind is SyncCadencePolicy.IdleWebhook or SyncCadencePolicy.IdleReturns && await ScheduledJobProducer.WebhookHealthyAsync(db, policy.TenantId, policy.ConnectionId, now, cancellationToken);
        var inputs = await CadenceInputsAsync(policy.TenantId, policy.ConnectionId, connection.PlatformCode, connection.SettingsJson, [policy.ResourceType], webhookHealthy, cancellationToken);
        return Map(policy) with { Cadence = CadenceView(policy, connection.PlatformCode, connection.Environment, inputs, now) };
    }

    // Checks one policy change and applies it to the tracked entity without saving.
    private async Task<ServiceResult<StagedSyncPolicy>> StageSyncPolicyAsync(Guid tenantId, Guid id, string resourceType, long? expectedVersion, UpdateSyncPolicyCommand command, CancellationToken cancellationToken, bool elevated)
    {
        var normalized = resourceType.Trim().ToUpperInvariant();
        // A write switch (price, stock, shipment, return, PTT AVM manual) is a permission like the master external-write
        // switch, so it is the owner's or an administrator's to change (YENİ-03), in either direction.
        if (!elevated && MarketplaceExternalWritePolicies.IsPermissionPolicy(normalized))
            return ServiceResult<StagedSyncPolicy>.Fail("PERMISSION_DENIED", "Dış yazma akışlarını yalnız sahip veya yönetici değiştirebilir.", 403);
        if (normalized == "PRODUCTS") return ServiceResult<StagedSyncPolicy>
            .Fail("PRODUCT_SYNC_MANUAL_ONLY", "Ürün çekimi yalnızca panelden manuel başlatılabilir.", 422);
        if (!ResourceTypes.Contains(normalized)) return Invalid<StagedSyncPolicy>("resourceType",
            "Bu bağlantı için desteklenen sync resource türü değil.");
        var minimumInterval = MarketplaceExternalWritePolicies.IsPermissionPolicy(normalized) ? 0 : 30;
        var maximumInterval = MarketplaceExternalWritePolicies.IsPermissionPolicy(normalized) ? 86_400 : ScheduledOrderPollingCadencePolicy.MaximumIntervalSeconds;
        if (!command.ResetToDefault
            && (command.IntervalSeconds < minimumInterval || command.IntervalSeconds > maximumInterval
                || command.OverlapSeconds is < 0 or > 1_209_599
                || command.JitterSeconds is < 0 or > 3_600)) return Invalid<StagedSyncPolicy>("interval",
            MarketplaceExternalWritePolicies.IsPermissionPolicy(normalized) ? "Dış yazma sıklığı anında veya 30 saniye-24 saat arasında olmalıdır."
            : "Sync aralığı 30 saniye-72 saat, overlap 0-14 gün ve jitter 0-1 saat arasında olmalıdır.");
        var connection = await db.PlatformConnections.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id && x.Status != "DELETED"
                && (x.PlatformCode == PlatformCodes.Trendyol || x.PlatformCode == PlatformCodes.Shopify || x.PlatformCode == PlatformCodes.Hepsiburada || x.PlatformCode == PlatformCodes.N11
                    || x.PlatformCode == PlatformCodes.Pazarama || x.PlatformCode == PlatformCodes.PttAvm),
                cancellationToken);
        if (connection is null) return NotFound<StagedSyncPolicy>();
        if (!ActiveIntegrationScope.Contains(connection.PlatformCode)) return Deferred<StagedSyncPolicy>();
        if (normalized == MarketplaceExternalWritePolicies.Manual && connection.PlatformCode != PlatformCodes.PttAvm) return Invalid<StagedSyncPolicy>("resourceType", "Bu bağlantı için desteklenen sync resource türü değil.");
        if (command.Enabled && MarketplaceSyncPolicyRules.RequiresExternalWrites(normalized) && !WritesEnabled(connection.SettingsJson))
            return ServiceResult<StagedSyncPolicy>.Fail("EXTERNAL_WRITES_DISABLED", "Dış yazma kapalıyken bu otomatik akış açılamaz.", 422);
        if (command.Enabled && connection.PlatformCode == PlatformCodes.Hepsiburada)
        {
            var requiredCapability = normalized switch
            {
                MarketplaceExternalWritePolicies.Price => MarketplaceCapabilities.PriceWrite,
                MarketplaceExternalWritePolicies.Stock => MarketplaceCapabilities.InventoryWrite,
                MarketplaceExternalWritePolicies.Shipment => MarketplaceCapabilities.ShipmentWrite,
                MarketplaceExternalWritePolicies.Return => MarketplaceCapabilities.ReturnWrite,
                _ => null
            };
            if (requiredCapability is not null && !await HasVerifiedWriteEvidenceAsync(connection, cancellationToken, requiredCapability))
                return ServiceResult<StagedSyncPolicy>.Fail("EXTERNAL_WRITE_EVIDENCE_REQUIRED", "Bu pazaryerine yazma açılamadı: bu mağaza için yazmanın pazaryerinin test ortamında doğrulanmış olması gerekir.", 422);
        }
        var defaults = ScheduledJobProducer.DefaultPolicyValues(configuration, connection.PlatformCode, normalized);
        var policy = await db.ConnectionSyncPolicies.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == id && x.ResourceType == normalized, cancellationToken);
        var isNew = policy is null;
        // The cadence a user saves is kept as it is and must lie within the marketplace's bounds (SyncCadencePolicy).
        // A save that keeps the interval it had (switching the flow on or off) is not checked again.
        var bounds = SyncCadencePolicy.For(connection.PlatformCode, normalized);
        if (!command.ResetToDefault && bounds is not null && (isNew || policy!.IntervalSeconds != command.IntervalSeconds)
            && (command.IntervalSeconds < bounds.MinimumSeconds || command.IntervalSeconds > bounds.MaximumSeconds))
            return Invalid<StagedSyncPolicy>("intervalSeconds", $"Bu akışın sıklığı {CadenceText(bounds.MinimumSeconds)} ile {CadenceText(bounds.MaximumSeconds)} arasında olmalıdır. {bounds.Basis}");
        var idleKind = SyncCadencePolicy.IdleKind(connection.PlatformCode, normalized);
        if (!command.ResetToDefault && command.IdleIntervalSeconds is > 0 and var idle)
        {
            if (idleKind is null || bounds is null) return Invalid<StagedSyncPolicy>("idleIntervalSeconds", "Bu akışta seyrekleşme yok.");
            if (idle < command.IntervalSeconds || idle > bounds.MaximumSeconds)
                return Invalid<StagedSyncPolicy>("idleIntervalSeconds", $"Seyrek sıklık, akışın sıklığı ({CadenceText(command.IntervalSeconds)}) ile {CadenceText(bounds.MaximumSeconds)} arasında olmalıdır.");
        }
        if (policy is null)
        {
            if (expectedVersion is not null) return NotFound<StagedSyncPolicy>();
            policy = new ConnectionSyncPolicy
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = id,
                ResourceType = normalized,
                Version = 1
            };
            db.ConnectionSyncPolicies.Add(policy);
        }
        else
        {
            if (expectedVersion is null) return ServiceResult<StagedSyncPolicy>
            .Fail("PRECONDITION_REQUIRED", "Senkronizasyon ayarının sürümü gönderilmedi; sayfayı yenileyip yeniden deneyin.", 428);
            if (policy.Version != expectedVersion) return Precondition<StagedSyncPolicy>(policy.Version); policy.BumpVersion();
        }
        // Only a save that changes the cadence makes the policy the user's own (the scheduler then never upgrades it
        // to a newer default); a reset puts the default back and lets later defaults reach it again.
        var saved = command.ResetToDefault && defaults is { } reset ? reset : (command.IntervalSeconds, command.OverlapSeconds, command.JitterSeconds);
        var current = isNew ? defaults : (policy.IntervalSeconds, policy.OverlapSeconds, policy.JitterSeconds);
        policy.UserDefined = !command.ResetToDefault && ScheduledJobProducer.MarksUserDefined(!isNew && policy.UserDefined, current, saved);
        // The stock retry row, once saved (also a switch or a reset), is the user's own: the retired rows no longer stand in
        // for it (ScheduledJobProducer.StockRetryEnabled).
        if (normalized == ScheduledJobProducer.StockRetryPolicy) policy.UserDefined = true;
        if (command.ResetToDefault) { policy.IdleBackoffEnabled = true; policy.IdleIntervalSeconds = null; }
        else
        {
            if (command.IdleBackoffEnabled is { } idleEnabled) policy.IdleBackoffEnabled = idleEnabled;
            if (command.IdleIntervalSeconds is { } idleSeconds) policy.IdleIntervalSeconds = idleSeconds > 0 ? idleSeconds : null;
        }
        var switchedOn = command.Enabled && (isNew || !policy.Enabled);
        policy.IntervalSeconds = saved.Item1; policy.OverlapSeconds = saved.Item2; policy.JitterSeconds = saved.Item3; policy.Enabled = command.Enabled;
        // The moment the flow was switched on (OrderReadStallPolicy counts a stalled read from it, review B1, 7 Dec 2026).
        if (switchedOn) policy.EnabledAt = timeProvider.GetUtcNow();
        return ServiceResult<StagedSyncPolicy>.Ok(new(policy, connection, switchedOn, idleKind));
    }

    // What the scheduler looks at besides the policy: notification health, the last question, open returns and the
    // last new return; each is read only when one of the given policies needs it.
    private sealed record CadenceInputs(bool WebhookHealthy, DateTimeOffset? LastQuestionAt, bool HasOpenReturns, DateTimeOffset? LastNewReturnAt, bool StockReconcileHeld);

    private async Task<CadenceInputs> CadenceInputsAsync(Guid tenantId, Guid connectionId, string platformCode, string settingsJson, IReadOnlyCollection<string> resourceTypes, bool webhookHealthy, CancellationToken cancellationToken)
    {
        // The scheduler queues a stock reconciliation only while the automatic price/stock writes are open
        // (ScheduledJobProducer.EnqueueDueAsync, decision A); otherwise the flow is held, not late.
        var stockReconcileHeld = resourceTypes.Any(ScheduledJobProducer.IsStockReconcilePolicy)
            && !(WritesEnabled(settingsJson) && await AutomaticPriceStockWrites.IsOpenAsync(db, tenantId, connectionId, cancellationToken));
        var lastQuestionAt = resourceTypes.Contains("QUESTIONS")
            ? await db.MarketplaceQuestions.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId).MaxAsync(x => (DateTimeOffset?)x.CreatedAt, cancellationToken)
            : null;
        var returns = resourceTypes.Contains("RETURNS") || resourceTypes.Contains("RETURN_LIFECYCLE");
        var hasOpenReturns = !returns || await ScheduledJobProducer.OpenReturnClaimsExistAsync(db, tenantId, connectionId, platformCode, cancellationToken);
        var lastNewReturnAt = resourceTypes.Contains("RETURNS")
            ? await db.ReturnClaims.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId).MaxAsync(x => (DateTimeOffset?)x.CreatedAt, cancellationToken)
            : null;
        return new CadenceInputs(webhookHealthy, lastQuestionAt, hasOpenReturns, lastNewReturnAt, stockReconcileHeld);
    }

    // The cadence of one policy as the scheduler keeps it (ScheduledJobProducer.EnqueueDueAsync), its bounds and idle rule.
    private SyncCadenceView? CadenceView(ConnectionSyncPolicy policy, string platformCode, string? environment, CadenceInputs inputs, DateTimeOffset now)
    {
        if (SyncCadencePolicy.For(platformCode, policy.ResourceType) is not { } bounds) return null;
        var baseSeconds = Math.Clamp(policy.IntervalSeconds, 30, ScheduledOrderPollingCadencePolicy.MaximumIntervalSeconds);
        var idleKind = SyncCadencePolicy.IdleKind(platformCode, policy.ResourceType);
        var effective = SyncCadencePolicy.EffectiveSeconds(platformCode, policy.ResourceType, environment, baseSeconds, policy.IdleBackoffEnabled,
            policy.IdleIntervalSeconds, inputs.WebhookHealthy, inputs.LastQuestionAt, now, inputs.HasOpenReturns, inputs.LastNewReturnAt);
        var withoutIdle = SyncCadencePolicy.EffectiveSeconds(platformCode, policy.ResourceType, environment, baseSeconds, false, null, false, null, now);
        var withoutStage = SyncCadencePolicy.EffectiveSeconds(platformCode, policy.ResourceType, null, baseSeconds, false, null, false, null, now);
        // A scan the scheduler does not queue at all right now says why instead of an interval.
        var heldReason = policy.ResourceType == "RETURN_LIFECYCLE" && !inputs.HasOpenReturns ? "Açık iade yok"
            : inputs.StockReconcileHeld && ScheduledJobProducer.IsStockReconcilePolicy(policy.ResourceType) ? "Otomatik fiyat/stok yazma kapalı"
            : null;
        return new SyncCadenceView(
            effective,
            ScheduledJobProducer.DefaultPolicyValues(configuration, platformCode, policy.ResourceType)?.IntervalSeconds ?? policy.IntervalSeconds,
            bounds.MinimumSeconds,
            bounds.MaximumSeconds,
            bounds.Basis,
            idleKind,
            policy.IdleBackoffEnabled,
            idleKind is null ? null : SyncCadencePolicy.IdleSeconds(platformCode, policy.ResourceType, baseSeconds, policy.IdleIntervalSeconds),
            SyncCadencePolicy.DefaultIdleSeconds(platformCode, policy.ResourceType),
            effective > withoutIdle,
            withoutIdle > withoutStage,
            heldReason);
    }

    private static string CadenceText(int seconds) =>
        seconds % 86_400 == 0 ? $"{seconds / 86_400} gün"
        : seconds % 3600 == 0 ? $"{seconds / 3600} saat"
        : seconds % 60 == 0 ? $"{seconds / 60} dakika"
        : $"{seconds} saniye";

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
        if (missing.Length == 0) return;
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
    private async Task<bool> HasVerifiedWriteEvidenceAsync(PlatformConnection connection, CancellationToken cancellationToken, params string[] capabilityCodes)
    {
        var capabilities = await db.PlatformCapabilities.AsNoTracking()
            .Where(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id && capabilityCodes.Contains(x.Code))
            .ToListAsync(cancellationToken);
        return capabilityCodes.All(code => CapabilityEvidencePolicy.IsVerifiedWriteCapability(capabilities.SingleOrDefault(x => x.Code == code), connection, code));
    }

    internal const string ScopeImmutableMessage = "Ortam ya da mağaza değiştirilemez; yeni bir bağlantı ekleyin.";

    private static ServiceResult<ConnectionView> ScopeImmutable(string field) =>
        ServiceResult<ConnectionView>.Fail("CONNECTION_SCOPE_IMMUTABLE", ScopeImmutableMessage, 422, new Dictionary<string, string[]> { [field] = [ScopeImmutableMessage] });

    private Task<bool> HasCredential(Guid tenantId, Guid id, CancellationToken cancellationToken) => db.PlatformCredentials.AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == id && x.RevokedAt == null, cancellationToken);
    private async Task DisableExternalWriteAutomationAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var platformCode = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == connectionId)
            .Select(x => x.PlatformCode)
            .SingleOrDefaultAsync(cancellationToken);
        var policies = await db.ConnectionSyncPolicies
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Enabled)
            .ToListAsync(cancellationToken);
        // The stock reconcile schedule stays as it is: the scheduler queues it only while the automatic writes are open.
        foreach (var policy in policies.Where(x => MarketplaceExternalWritePolicies.IsPolicy(x.ResourceType)))
        {
            policy.Enabled = false;
            policy.BumpVersion();
        }

        var jobs = await db.IntegrationJobs
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId
                && (x.JobType == MarketplaceJobTypes.StockReconciliation
                    || x.JobType == MarketplaceJobTypes.PriceInventorySync
                    || x.JobType == MarketplaceJobTypes.StockProjectionDispatch
                    || platformCode == PlatformCodes.Hepsiburada && (x.JobType == MarketplaceJobTypes.ProductCreate || x.JobType == MarketplaceJobTypes.ProductUpdate))
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled))
            .ToListAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        foreach (var job in jobs)
            Jobs.JobStateMachine.Cancel(db, job, now, code: null, summary: null, Jobs.JobEvent.None);
        // K2: one "jobs" event for the jobs closed together (a connection may hold many), not one per job.
        Jobs.JobStateMachine.PublishBulk(db, tenantId, now, JobStatus.Cancelled, jobs.Count);
    }

    private async Task CancelScheduledSyncsAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var jobs = await db.IntegrationJobs.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId
            && x.JobDedupKey.StartsWith("scheduled:")
            && (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled)).ToListAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        foreach (var job in jobs)
            Jobs.JobStateMachine.Cancel(db, job, now, code: null, summary: null, Jobs.JobEvent.None);
        Jobs.JobStateMachine.PublishBulk(db, tenantId, now, JobStatus.Cancelled, jobs.Count);
    }
    private async Task QueueActivationBootstrapAsync(Guid tenantId, PlatformConnection connection, CancellationToken cancellationToken)
    {
        var prefix = $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connection.Id:N}:{connection.Version}:";
        var correlationId = $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connection.Id:N}:{connection.Version}";
        var includeHepsiburadaCatalog = connection.PlatformCode != PlatformCodes.Hepsiburada
            || ShouldBootstrapHepsiburadaCatalogReferences(connection.Environment, configuration[$"{HepsiburadaOptions.SectionName}:ProductionCatalogBaseAddress"]);
        foreach (var item in CreateInitialDataSyncPlan(connection.PlatformCode, connection.Id, includeHepsiburadaCatalog))
            AddBootstrapJob(tenantId, connection.Id, item.JobType, $"{prefix}{item.KeySuffix}", item.PayloadJson, correlationId);
        // The pause's customer questions and payouts are read at once too (reads only), under a key of their own: the
        // activation-bootstrap prefix holds the incremental order reads back while any of its jobs is open, and a question
        // or finance read waiting on a quota must never delay new orders. The question read goes back to its last success
        // (MarketplaceQuestionService.CatchUpStart), the finance read too (FinanceGapPolicy, n11 RewalkAfterGap).
        var readsPrefix = $"{ReactivationCatchUpPolicy.ReadsPrefix}{connection.Id:N}:{connection.Version}:";
        foreach (var item in ActivationReads(connection.PlatformCode, connection.Environment, connection.Id))
            AddBootstrapJob(tenantId, connection.Id, item.JobType, $"{readsPrefix}{item.KeySuffix}", item.PayloadJson, correlationId);
        await SnapshotPauseAsync(tenantId, connection, cancellationToken);
    }

    // What the catch-up note compares with (ReactivationCatchUpNotice): each data kind's last successful read before this
    // activation, kept on a cursor row of its own because the reads move those cursors right after.
    private async Task SnapshotPauseAsync(Guid tenantId, PlatformConnection connection, CancellationToken cancellationToken)
    {
        var cursors = await db.SyncCursors.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connection.Id && (x.ResourceType == "ORDERS_HOT" || x.ResourceType == "RETURNS" || x.ResourceType == "FINANCE"))
            .Select(x => new { x.ResourceType, x.LastSuccessAt })
            .ToListAsync(cancellationToken);
        var questions = await db.MarketplaceQuestionSyncStates.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connection.Id)
            .Select(x => x.LastSuccessAt)
            .FirstOrDefaultAsync(cancellationToken);
        DateTimeOffset? Of(string resource) => cursors.FirstOrDefault(x => x.ResourceType == resource)?.LastSuccessAt;
        var snapshot = new ReactivationPause(connection.Version, connection.DisabledAt, Of("ORDERS_HOT"), Of("RETURNS"), questions, Of("FINANCE"));
        var row = await db.SyncCursors.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connection.Id && x.ResourceType == ReactivationCatchUpPolicy.PauseResource, cancellationToken);
        if (row is null)
        {
            row = new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connection.Id, ResourceType = ReactivationCatchUpPolicy.PauseResource, Version = 1 };
            db.SyncCursors.Add(row);
        }
        SyncCursorWrites.SetCursor(row, ReactivationCatchUpPolicy.Serialize(snapshot));
        row.LastAttemptAt = timeProvider.GetUtcNow();
        // Open (LastSuccessAt null) until the note is final or the activation is abandoned; LastSliceAt marks a written
        // "still running" note. A new activation replaces an earlier one that never got its note.
        SyncCursorWrites.MarkSuccess(row, null);
        row.LastSliceAt = null;
        row.BumpVersion();
    }

    internal static IReadOnlyList<InitialDataSyncJobPlanItem> ActivationReads(string platformCode, string? environment, Guid connectionId)
    {
        var platform = platformCode.Trim().ToUpperInvariant();
        var reads = new List<InitialDataSyncJobPlanItem>();
        if (platform is PlatformCodes.Trendyol or PlatformCodes.Hepsiburada or PlatformCodes.N11 or PlatformCodes.Pazarama)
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
        if (platform is not (PlatformCodes.Trendyol or PlatformCodes.Shopify or PlatformCodes.Hepsiburada or PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm)) return jobs;
        // The marketplace lists the panel needs before mapping and publishing (ConnectionReferencePlan): the category
        // tree everywhere (Shopify: the store's own product types; PTT AVM: a tree only), the brand list on Trendyol and
        // Pazarama (product create needs the brand mapping). The tree read then queues the field and value lists of the
        // categories already mapped on this connection, so a re-activated connection has them again too.
        // Hepsiburada's catalog comes after its orders, as before.
        var referenceType = MarketplaceJobTypes.ForPlatform(platform, MarketplaceJobTypes.ReferenceSync);
        var references = ConnectionReferencePlan.RootResources(platform, includeHepsiburadaCatalog)
            .Select(resource => new InitialDataSyncJobPlanItem(referenceType, resource.ToLowerInvariant(),
                ConnectionReferencePlan.RootPayload(connectionId, resource, resource == "CATEGORIES" && ConnectionReferencePlan.SupportsCategoryAttributes(platform))))
            .ToList();
        if (platform != PlatformCodes.Hepsiburada) jobs.AddRange(references);
        var orderType = MarketplaceJobTypes.ForPlatform(platform, MarketplaceJobTypes.OrderRecoverySync);
        jobs.Add(new(orderType, "orders", JsonSerializer.Serialize(new { connectionId, externalOrderId = (string?)null, full = true })));

        // A product import is never part of this plan: Verileri Çek and an activation started a full Hepsiburada catalog
        // scan nobody asked for (26 Oct 2026). Products come in from the product import page, with its own options.
        if (platform == PlatformCodes.Hepsiburada) jobs.AddRange(references);

        if (CreateReturnActivationBootstrap(platform, connectionId) is { } initialReturns)
            jobs.Add(new(initialReturns.JobType, "returns", initialReturns.PayloadJson));
        return jobs;
    }

    internal static (string JobType, string PayloadJson)? CreateReturnActivationBootstrap(string platformCode, Guid connectionId)
    {
        var normalizedPlatform = platformCode.Trim().ToUpperInvariant();
        // n11, Pazarama, PTT AVM and Shopify returns are part of the first import too, instead of waiting for the first
        // scheduled read.
        if (normalizedPlatform is not (PlatformCodes.Trendyol or PlatformCodes.Shopify or PlatformCodes.Hepsiburada or PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm)) return null;
        return (
            MarketplaceJobTypes.ForPlatform(normalizedPlatform, MarketplaceJobTypes.ReturnSync),
            JsonSerializer.Serialize(new { connectionId, forceFull = true }));
    }

    private void AddBootstrapJob(Guid tenantId, Guid connectionId, string type, string dedup, string payload, string correlationId)
    {
        var job = NewJob(tenantId, connectionId, type, dedup, payload, correlationId);
        // Keep activation/manual bootstrap jobs in the hot lane. Incremental
        // priority-0 work is continuously produced, so priority 1 can starve.
        // These queued plans are read-only imports; giving them the hot priority
        // lets older snapshots drain before newer incremental work.
        job.Priority = InitialDataSyncPriority;
        db.IntegrationJobs.Add(job);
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
    private async Task<HashSet<Guid>> ActiveCredentialConnectionIds(Guid tenantId, IEnumerable<Guid> connectionIds,
        CancellationToken cancellationToken) =>
        (await db.PlatformCredentials.AsNoTracking()
            .Where(x => x.TenantId == tenantId && connectionIds.Contains(x.ConnectionId) && x.RevokedAt == null).Select(x => x.ConnectionId)
            .ToListAsync(cancellationToken))
            .ToHashSet();
    private Guid Decode(string? cursor) => cursors.TryDecode(cursor, out var id) ? id : throw new ArgumentException("Cursor geçersiz veya süresi dolmuş.", nameof(cursor));
    private PageResult<TView> Page<TEntity, TView>(List<TEntity> rows, int limit, Func<TEntity, TView> map) where TEntity
        : class
    {
        var hasMore = rows.Count > limit; var items = rows.Take(limit).Select(map).ToList(); var next = hasMore
            ? cursors.Encode((Guid)typeof(TEntity).GetProperty("Id")!.GetValue(rows[limit - 1])!) : null; return new(items, next, hasMore);
    }
    private ConnectionView Map(PlatformConnection x, bool hasCredential)
    {
        var externalWritesEnabled = configuration.GetValue<bool>("FeatureFlags:ExternalWrites") && (x.PlatformCode == PlatformCodes.Trendyol
            ? ReadSettings(x).ExternalWritesEnabled
            : x.PlatformCode == PlatformCodes.Hepsiburada
                ? ReadHepsiburadaSettings(x).ExternalWritesEnabled
                : x.PlatformCode == PlatformCodes.Shopify
                    ? ReadShopifySettings(x).ExternalWritesEnabled
                    : x.PlatformCode == PlatformCodes.N11
                        ? ReadN11Settings(x).ExternalWritesEnabled
                    : x.PlatformCode == PlatformCodes.Pazarama
                        ? ReadPazaramaSettings(x).ExternalWritesEnabled
                    : x.PlatformCode == PlatformCodes.PttAvm
                        ? ReadPttAvmSettings(x).ExternalWritesEnabled
                        : x.PlatformCode == "TRENDYOL_EFATURAM" && ReadEfaturamSettings(x).ExternalWritesEnabled);
        var invoiceCreationEnabled = MarketplaceInvoiceCreationPolicy.IsEnabled(x.PlatformCode, x.SettingsJson);
        var n11Settings = x.PlatformCode == PlatformCodes.N11 ? ReadN11Settings(x) : null;
        return new(x.Id, x.PublicId, x.PlatformCode, x.Environment, x.DisplayName, x.ExternalStoreId, x.Status, x.ApiVersion, x.LastTestedAt,
            x.LastSuccessAt, x.LastErrorCode, hasCredential, externalWritesEnabled, x.Version, invoiceCreationEnabled,
            n11Settings?.N11ShipmentTemplate, n11Settings?.N11PreparingDay, x.DisabledAt);
    }
    private static SyncPolicyView Map(ConnectionSyncPolicy x) =>
        new(x.Id, x.ResourceType, x.IntervalSeconds, x.OverlapSeconds, x.JitterSeconds, x.Enabled, x.Version,
            RequiresExternalWrites: MarketplaceSyncPolicyRules.RequiresExternalWrites(x.ResourceType));
    private static WebhookSubscriptionView Map(WebhookSubscription x) => new(x.Id, x.AuthenticationType, x.Status, x.ExternalSubscriptionId, x.VerifiedAt, x.LastReceivedAt, x.Version);
    private static ConnectionSettings ReadSettings(PlatformConnection value) { try { return JsonSerializer.Deserialize<ConnectionSettings>(value.SettingsJson) ?? new("", false); } catch (JsonException) { return new("", false); } }
    private static ShopifyConnectionSettings ReadShopifySettings(PlatformConnection value)
    {
        try
        {
            return JsonSerializer.Deserialize<ShopifyConnectionSettings>(value.SettingsJson)
        ?? new(false, MarketplaceInvoiceCreationPolicy.IsEnabled(value.PlatformCode, value.SettingsJson));
        }
        catch (JsonException) { return new(false, MarketplaceInvoiceCreationPolicy.IsEnabled(value.PlatformCode, value.SettingsJson)); }
    }
    private static HepsiburadaConnectionSettings ReadHepsiburadaSettings(PlatformConnection value)
    {
        try
        {
            return JsonSerializer.Deserialize<HepsiburadaConnectionSettings>(value.SettingsJson)
        ?? new(false, MarketplaceInvoiceCreationPolicy.IsEnabled(value.PlatformCode, value.SettingsJson));
        }
        catch (JsonException) { return new(false, MarketplaceInvoiceCreationPolicy.IsEnabled(value.PlatformCode, value.SettingsJson)); }
    }
    private static N11ConnectionSettings ReadN11Settings(PlatformConnection value) { try { return JsonSerializer.Deserialize<N11ConnectionSettings>(value.SettingsJson) ?? new(false); } catch (JsonException) { return new(false); } }
    private static PazaramaConnectionSettings ReadPazaramaSettings(PlatformConnection value) { try { return JsonSerializer.Deserialize<PazaramaConnectionSettings>(value.SettingsJson) ?? new(false); } catch (JsonException) { return new(false); } }
    private static PttAvmConnectionSettings ReadPttAvmSettings(PlatformConnection value) { try { return JsonSerializer.Deserialize<PttAvmConnectionSettings>(value.SettingsJson) ?? new(false); } catch (JsonException) { return new(false); } }
    private static string[] CapabilityCodesFor(string platformCode) => platformCode switch
    {
        PlatformCodes.Trendyol => TrendyolCapabilityCodes,
        PlatformCodes.Shopify => ShopifyCapabilityCodes,
        PlatformCodes.Hepsiburada => HepsiburadaCapabilityCodes,
        PlatformCodes.N11 => N11CapabilityCodes,
        PlatformCodes.Pazarama => PazaramaCapabilityCodes,
        PlatformCodes.PttAvm => PttAvmCapabilityCodes,
        _ => EfaturamCapabilityCodes
    };
    private static TrendyolEFaturamConnectionSettings ReadEfaturamSettings(PlatformConnection value)
    {
        try
        {
            return JsonSerializer.Deserialize<TrendyolEFaturamConnectionSettings>(value.SettingsJson)
        ?? new(false);
        }
        catch (JsonException) { return new(false); }
    }
    private bool WritesEnabled(string settingsJson)
    {
        if (!configuration.GetValue<bool>("FeatureFlags:ExternalWrites")) return false;
        return MarketplaceHub.Application.ConnectionSettings.ExternalWritesEnabled(settingsJson);
    }
    private static string Mask(string value) => value.Length <= 4 ? "****" : $"****{value[^4..]}";
    private static string N11InvalidCharacters(string field) => $"N11 {field} değerinde geçersiz karakter var. Değeri N11 satıcı panelindeki Hesabım → API Hesapları ekranından yeniden kopyalayın; yalnız harf, rakam ve işaretler kullanılabilir.";
    private static string PazaramaInvalidCharacters(string field) =>
        $"Pazarama {field} değerinde geçersiz karakter var. Değeri Pazarama satıcı panelindeki Hesabım → Entegrasyon Bilgileri ekranından yeniden kopyalayın; yalnız harf, rakam ve işaretler kullanılabilir.";
    private static string PttAvmInvalidCharacters(string field) =>
        $"PttAVM {field} değerinde geçersiz karakter var. Değeri PttAVM satıcı panelindeki Hesap Yönetimi › Entegrasyon Bilgileri ekranından yeniden kopyalayın; yalnız harf, rakam ve işaretler kullanılabilir.";
    private const string PttAvmStoreIdMessage = Adapters.PttAvm.PttAvmErrorAdvice.StoreIdInvalid;
    private static string? PttAvmStoreId(string? value) => Adapters.PttAvm.PttAvmHttpClient.StoreId(value);
    // The API password is sent as typed (PasswordText): only invisible characters a copy may bring along and the
    // surrounding spaces are dropped; a control character can never be part of it.
    internal static string? PttAvmPasswordValue(string? value)
    {
        if (value is null) return null;
        var cleaned = new string(value.Where(character => character is not ('​' or '‌' or '‍' or '⁠' or '﻿')).ToArray()).Trim();
        return cleaned.Length > 0 && !cleaned.Any(char.IsControl) ? cleaned : null;
    }
    private static string? NormalizeShopifyStore(string value)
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
    private static string MaskEmail(string value) { var separator = value.IndexOf('@'); return separator <= 1 ? "***" : value[..1] + "***" + value[separator..]; }
    private IntegrationJob NewJob(Guid tenantId, Guid connectionId, string type, string dedup, string payload, string correlationId) =>
        IntegrationJobFactory.New(new IntegrationJobRequest(tenantId, connectionId, type, payload, dedup, correlationId, timeProvider.GetUtcNow()));
    internal const string UnsendableUserAgentMessage = "User-Agent kimliğinde Türkçe karakter (ç, ğ, ı, İ, ö, ş, ü) veya özel/kontrol karakteri kullanılamaz; bu kimlikle Trendyol’a hiçbir istek gönderilemez. Örn. “123456 - Ravencia”.";

    private static ServiceResult<T> Invalid<T>(string field, string message) => ServiceResult<T>.Fail("VALIDATION_FAILED", message, 422, new Dictionary<string, string[]> { [field] = [message] });
    private static ServiceResult<T> Deferred<T>() => ServiceResult<T>.Fail("PLATFORM_OUT_OF_SCOPE", "Bu platform için işlem henüz desteklenmiyor.", 409);
    private static ServiceResult<T> NotFound<T>() => ServiceResult<T>.Fail("RESOURCE_NOT_FOUND", "Kayıt bulunamadı.", 404);
    private static ServiceResult<T> Precondition<T>(long version) => ServiceResult<T>.Fail("CONCURRENCY_CONFLICT", "Kayıt siz düzenlerken başka bir işlemle güncellendi. Sayfayı yenileyip tekrar deneyin.", 412);
    private sealed record CredentialPayload(string ApiKey, string ApiSecret);
    private sealed record ShopifyCredentialPayload(string AccessToken);
    private sealed record ConnectionSettings(string UserAgentIdentity, bool ExternalWritesEnabled, bool InvoiceCreationEnabled = true);
    private sealed record ShopifyConnectionSettings(bool ExternalWritesEnabled, bool InvoiceCreationEnabled = true);
    // Hepsiburada settings stored before this switch existed carry no InvoiceCreationEnabled; the invoicing flow has
    // always read that as on (MarketplaceInvoiceCreationPolicy) and Hepsiburada invoices were issued and delivered that
    // way, so the default keeps it on.
    private sealed record HepsiburadaConnectionSettings(bool ExternalWritesEnabled, bool InvoiceCreationEnabled = true);
    // Invoice creation stays off until the n11 invoice-link phase is live. The shipment
    // template (the template name in the n11 seller panel) and preparing day are written
    // into every n11 product create; n11 requires both.
    private sealed record N11ConnectionSettings(bool ExternalWritesEnabled, bool InvoiceCreationEnabled = false, string? N11ShipmentTemplate = null, int N11PreparingDay = N11ProductPublicationComposer.DefaultPreparingDay);
    // Pazarama invoice creation stays off until its invoice-link phase is live; Pazarama
    // contracted cargo is the only cargo model (docs/PAZARAMA-ENTEGRASYON-PLANI.md §2).
    private sealed record PazaramaConnectionSettings(bool ExternalWritesEnabled, bool InvoiceCreationEnabled = false);
    // PTT AVM starts with external writes and invoice creation off; each write is opened with the owner's
    // approval (docs/PTTAVM-ENTEGRASYON-PLANI.md §5.3).
    private sealed record PttAvmConnectionSettings(bool ExternalWritesEnabled, bool InvoiceCreationEnabled = false);
    private sealed record PttAvmCredentialPayload(string Username, string Password);
    private sealed record WebhookVerifierPayload(string? Username, string? Password, string? ApiKey, string? ClientSecret);
}

// G5: the settings that decide what the panel does on the marketplace's side (writing to it, creating invoices) and which
// store or environment it talks to. A value sent back unchanged is not a change, so an edit form that posts every field
// still works for operations users.
internal static class ConnectionSettingsChangePolicy
{
    // The environment and store are no setting at all: they cannot be changed (MarketplaceConnectionService.ScopeImmutable).
    public static bool TouchesProtectedSettings(UpdateConnectionCommand command, bool currentExternalWrites, bool currentInvoiceCreation) =>
        command.ExternalWritesEnabled is { } writes && writes != currentExternalWrites
        || command.InvoiceCreationEnabled is { } invoices && invoices != currentInvoiceCreation;
}

internal static class ConnectionActivationPolicy
{
    // A disabled connection comes back only on a connection test newer than
    // the moment it was disabled; connections disabled before the time was
    // kept (DisabledAt null) keep the earlier rule.
    public static bool HasTestSinceDisabled(DateTimeOffset? lastSuccessAt, DateTimeOffset? disabledAt) =>
        disabledAt is null || lastSuccessAt > disabledAt;
}
