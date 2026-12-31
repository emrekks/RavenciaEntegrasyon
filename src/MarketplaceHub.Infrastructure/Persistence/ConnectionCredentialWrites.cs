using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Contracts;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using static MarketplaceHub.Infrastructure.Persistence.MarketplaceConnectionService;
using ConnectionSettings = MarketplaceHub.Infrastructure.Persistence.MarketplaceConnectionService.ConnectionSettings;

namespace MarketplaceHub.Infrastructure.Persistence;

// A new connection and a credential rotation (split out of MarketplaceConnectionService, 19 Dec 2026): the per-platform
// checks of the typed values, the protected credential row, the settings and the capability rows. Statements, checks and
// saves are those the service ran; MarketplaceConnectionService answers the interface through it.
internal sealed class ConnectionCredentialWrites(AppDbContext db, IDataProtectionProvider dataProtection, TimeProvider timeProvider, ConnectionViews views)
{
    private readonly IDataProtector _credentialProtector = dataProtection.CreateProtector(BoundSecret.CredentialPurpose);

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
        if (InvalidApiVersion(platform, apiVersion) is { } apiVersionError) return apiVersionError;
        if (string.IsNullOrWhiteSpace(command.DisplayName) || string.IsNullOrWhiteSpace(command.ExternalStoreId)) return Invalid<ConnectionView>("connection", "Ad ve mağaza kapsamı zorunludur.");
        var externalStoreId = platform == PlatformCodes.Shopify ? NormalizeShopifyStore(command.ExternalStoreId) : command.ExternalStoreId.Trim();
        if (platform == PlatformCodes.Shopify && externalStoreId is null) return Invalid<ConnectionView>("externalStoreId", "Shopify mağaza adı kısa ad veya myshopify.com adresi olarak girilmelidir.");
        // The User-Agent of every request starts with it, and Trendyol refuses one that is not the seller's number.
        if (platform == PlatformCodes.Trendyol && !externalStoreId!.All(char.IsAsciiDigit)) return Invalid<ConnectionView>("externalStoreId", "Trendyol Satıcı ID yalnız rakamlardan oluşur.");
        var shopify = platform == PlatformCodes.Shopify ? ShopifyCredential(command.ShopifyAccessToken, command.ShopifyClientId, command.ShopifyClientSecret) : null;
        if (platform == PlatformCodes.Shopify && shopify is null) return ShopifyCredentialMissing();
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
        await using var place = await TenantQuotas.HoldAsync(db, tenantId, TenantQuotaKind.Stores, cancellationToken);
        if (await TenantQuotas.RefusalAsync(db, tenantId, TenantQuotaKind.Stores, 1, cancellationToken) is { } full) return ServiceResult<ConnectionView>.Fail(TenantQuotas.ReachedCode, full, 409);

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
            ConnectedAt = now,
            OpeningState = ConnectionOpeningStates.New,
            // Its writes come on when it opens (NewStoreWrites); the test environment of a marketplace keeps its switches off.
            FirstSendState = environment == "PRODUCTION" && ActiveIntegrationScope.IsMarketplace(platform) ? FirstSendStates.Orders : null,
            SettingsJson = platform == PlatformCodes.Trendyol ? JsonSerializer.Serialize(new ConnectionSettings(TrendyolUserAgentPolicy.For(externalStoreId!), false, false))
                : platform == PlatformCodes.Shopify ? JsonSerializer.Serialize(new ShopifyConnectionSettings(false, false)) : platform == PlatformCodes.Hepsiburada
                ? JsonSerializer.Serialize(new HepsiburadaConnectionSettings(false, false)) : platform == PlatformCodes.N11
                ? JsonSerializer.Serialize(new N11ConnectionSettings(false)) : platform == PlatformCodes.Pazarama
                ? JsonSerializer.Serialize(new PazaramaConnectionSettings(false)) : platform == PlatformCodes.PttAvm
                ? JsonSerializer.Serialize(new PttAvmConnectionSettings(false))
                : JsonSerializer.Serialize(new TrendyolEFaturamConnectionSettings(false)),
            Version = 1
        };
        db.PlatformConnections.Add(connection);
        AddCapabilities(tenantId, connection, platform, environment);
        if (platform == PlatformCodes.Shopify)
        {
            db.PlatformCredentials.Add(new PlatformCredential
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connection.Id,
                CredentialType = shopify!.Type,
                ProtectedPayload = BoundSecret.ProtectForConnection(_credentialProtector, tenantId, connection.Id, shopify.Payload),
                MaskedHint = Mask(shopify.Shown),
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
                ProtectedPayload = BoundSecret.ProtectForConnection(_credentialProtector, tenantId, connection.Id, JsonSerializer.Serialize(new CredentialPayload(IntegratorIdentity.HepsiburadaUsername, command.HepsiburadaServiceKey!))),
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
        return ServiceResult<ConnectionView>.Ok(views.Map(connection, platform is PlatformCodes.Shopify or PlatformCodes.Hepsiburada or PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm));
    }

    // The Shopify app's credential as it is stored: its Client ID and Client Secret (a token of 24 hours is asked for with them,
    // ShopifyAuthenticationHandler), or the lasting token of an older app. Null when neither is whole.
    private static ShopifyAppCredential? ShopifyCredential(string? accessToken, string? clientId, string? clientSecret)
    {
        if (!string.IsNullOrWhiteSpace(accessToken)) return new("SHOPIFY_ACCESS_TOKEN", JsonSerializer.Serialize(new { AccessToken = accessToken.Trim() }), accessToken.Trim());
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret)) return null;
        return new("SHOPIFY_CLIENT_CREDENTIALS", JsonSerializer.Serialize(new { ClientId = clientId.Trim(), ClientSecret = clientSecret.Trim() }), clientId.Trim());
    }

    // Shown: what the masked hint is made of, never the secret.
    private sealed record ShopifyAppCredential(string Type, string Payload, string Shown)
    {
        public override string ToString() => nameof(ShopifyAppCredential);
    }

    private static ServiceResult<ConnectionView> ShopifyCredentialMissing() =>
        Invalid<ConnectionView>("shopifyClientId", "Shopify uygulamasının Client ID ve Client Secret bilgisi ya da uygulama tokenı zorunludur.");

    // The pinned API version each platform's connection is created with; null when the typed version is the pinned one.
    private static ServiceResult<ConnectionView>? InvalidApiVersion(string platform, string apiVersion)
    {
        if (platform == PlatformCodes.Trendyol && !string.Equals(apiVersion, "V2", StringComparison.OrdinalIgnoreCase)) return Invalid<ConnectionView>("apiVersion", "Trendyol marketplace bağlantısı yalnız Product Integration V2 kullanır.");
        if (platform == PlatformCodes.Shopify && !string.Equals(apiVersion, "2026-10", StringComparison.OrdinalIgnoreCase)) return Invalid<ConnectionView>("apiVersion", "Shopify bağlantısı yalnız GraphQL Admin API 2026-10 kullanır.");
        if (platform == PlatformCodes.Hepsiburada && !string.Equals(apiVersion, "V1.0", StringComparison.OrdinalIgnoreCase)) return Invalid<ConnectionView>("apiVersion", "Hepsiburada bağlantısı sipariş/listeleme API sürümü V1.0 ile pinlenmelidir.");
        if (platform == PlatformCodes.N11 && !string.Equals(apiVersion, "V1", StringComparison.OrdinalIgnoreCase)) return Invalid<ConnectionView>("apiVersion", "N11 bağlantısı REST API sürümü V1 ile pinlenmelidir.");
        if (platform == PlatformCodes.Pazarama && !string.Equals(apiVersion, "V1", StringComparison.OrdinalIgnoreCase)) return Invalid<ConnectionView>("apiVersion", "Pazarama bağlantısı API sürümü V1 ile pinlenmelidir.");
        if (platform == PlatformCodes.PttAvm && !string.Equals(apiVersion, "V1", StringComparison.OrdinalIgnoreCase)) return Invalid<ConnectionView>("apiVersion", "PttAVM bağlantısı API sürümü V1 ile pinlenmelidir.");
        if (platform == "TRENDYOL_EFATURAM" && !string.Equals(apiVersion, "1.0.0", StringComparison.OrdinalIgnoreCase)) return Invalid<ConnectionView>("apiVersion", "E-Faturam bağlantısı doğrulanmış doküman sürümü 1.0.0 ile pinlenmelidir.");
        return null;
    }

    // The new connection's capability rows, every one Unknown until the platform's own check proves it.
    private void AddCapabilities(Guid tenantId, PlatformConnection connection, string platform, string environment)
    {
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
        var hepsiburadaServiceKey = command.HepsiburadaServiceKey ?? command.ApiSecret;
        if (connection.PlatformCode == PlatformCodes.Hepsiburada && string.IsNullOrWhiteSpace(hepsiburadaServiceKey)) return Invalid<ConnectionView>("hepsiburadaServiceKey", "Hepsiburada servis anahtarı zorunludur.");
        var shopifyRotated = connection.PlatformCode == PlatformCodes.Shopify ? ShopifyCredential(command.ShopifyAccessToken, command.ShopifyClientId, command.ShopifyClientSecret) : null;
        if (connection.PlatformCode == PlatformCodes.Shopify && shopifyRotated is null) return ShopifyCredentialMissing();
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
            PlatformCodes.Hepsiburada => JsonSerializer.Serialize(new CredentialPayload(IntegratorIdentity.HepsiburadaUsername, hepsiburadaServiceKey!)),
            PlatformCodes.Shopify => shopifyRotated!.Payload,
            PlatformCodes.N11 => JsonSerializer.Serialize(new CredentialPayload(n11RotatedKey!, n11RotatedSecret!)),
            PlatformCodes.Pazarama => JsonSerializer.Serialize(new CredentialPayload(pazaramaRotatedId!, pazaramaRotatedSecret!)),
            PlatformCodes.PttAvm => JsonSerializer.Serialize(new PttAvmCredentialPayload(pttAvmRotatedUsername!, pttAvmRotatedPassword!)),
            _ => JsonSerializer.Serialize(efaturamCredential!)
        };
        var hint = connection.PlatformCode switch
        {
            PlatformCodes.Trendyol => Mask(command.ApiKey!),
            PlatformCodes.Hepsiburada => Mask(connection.ExternalStoreId.Trim()),
            PlatformCodes.Shopify => Mask(shopifyRotated!.Shown),
            PlatformCodes.N11 => Mask(n11RotatedKey!),
            PlatformCodes.Pazarama => Mask(pazaramaRotatedId!),
            PlatformCodes.PttAvm => Mask(pttAvmRotatedUsername!),
            _ => MaskEmail(efaturamCredential!.Email!)
        };
        var credentialType = connection.PlatformCode is PlatformCodes.Trendyol or PlatformCodes.Hepsiburada ? "BASIC" : connection.PlatformCode == PlatformCodes.Shopify
            ? shopifyRotated!.Type : connection.PlatformCode == PlatformCodes.N11 ? "APP_KEY_SECRET" : connection.PlatformCode == PlatformCodes.Pazarama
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
            connection.SettingsJson = JsonSerializer.Serialize(ReadShopifySettings(connection) with { InvoiceCreationEnabled = MarketplaceInvoiceCreationPolicy.IsEnabled(connection.PlatformCode, connection.SettingsJson) });
        else if (connection.PlatformCode == PlatformCodes.Hepsiburada)
            connection.SettingsJson = JsonSerializer.Serialize(ReadHepsiburadaSettings(connection));
        // A connection the owner switched off (or whose data is hidden) stays so: new keys never switch a store on.
        connection.LastTestedAt = null; connection.LastSuccessAt = null; connection.LastErrorCode = null; connection.LastErrorClass = null;
        if (connection.Status is not ("DISABLED" or "HIDDEN")) (connection.Status, connection.OpeningState) = ("DRAFT", connection.OpeningState ?? ConnectionOpeningStates.Waiting);
        connection.BumpVersion();
        foreach (var capability in await db.PlatformCapabilities.Where(x => x.TenantId == tenantId && x.ConnectionId == id)
            .ToListAsync(cancellationToken))
        {
            capability.SupportLevel = CapabilitySupportLevel.Unknown;
            capability.VerifiedAt = null; capability.EvidenceNote = "Credential rotasyonu sonrası yeniden doğrulama gerekiyor.";
            capability.BumpVersion();
        }
        await db.SaveChangesAsync(cancellationToken); return ServiceResult<ConnectionView>.Ok(views.Map(connection, true));
    }
}
