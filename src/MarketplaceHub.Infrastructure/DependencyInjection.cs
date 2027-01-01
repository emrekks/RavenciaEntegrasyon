using System.Security.Cryptography.X509Certificates;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Adapters.N11;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam;
using MarketplaceHub.Infrastructure.Bootstrap;
using MarketplaceHub.Infrastructure.Files;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Imports;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MarketplaceHub.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddMarketplaceInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connection = WithMaxPoolSize(WithoutJit(RequiredSecret(configuration, "ConnectionStrings:AppDb")), configuration["Database:MaxPoolSize"]);
        var credentialKey = Convert.FromBase64String(RequiredSecret(configuration, "Security:CredentialKey"));
        var filesRoot = PrivateFileStorage.RootFrom(configuration);
        var keysRoot = configuration["DataProtection:KeysRoot"] ?? Path.Combine(AppContext.BaseDirectory, "dp-keys");
        AddPersistenceAndIdentity(services, configuration, connection, keysRoot);
        AddPlatformServices(services, configuration, connection, credentialKey);
        AddCatalogAndReportServices(services);
        AddMarketplaceAdapters(services, configuration, connection);
        AddMarketplacePortsAndJobs(services);
        AddInvoicingServices(services, configuration);
        AddFilesAndBootstrap(services, configuration, filesRoot);
        AddInvoicingBillingClasses(services);
        AddCatalogClasses(services);
        AddInvoicingJobClasses(services);
        AddTenantQueryScope(services, configuration);
        return services;
    }

    // ARC-011 F2: the AppDbContext's tenant filter scope, one per DI scope (TenantQueryFilter). The switch Database:TenantFilter:Enforce
    // (default on since 21 Dec 2026, TenantQueryFilter.EnforcedByDefault; "false" leaves the filter out of the model) is read once here;
    // the request's tenant comes from the API's ITenantContextAccessor, which the worker does not register (its job scopes call
    // TenantQueryScope.Use with the leased job's tenant).
    private static void AddTenantQueryScope(IServiceCollection services, IConfiguration configuration)
    {
        var enforced = configuration.GetValue(TenantQueryFilter.SwitchKey, TenantQueryFilter.EnforcedByDefault);
        // F5: the write guard and the scope requirement, both counting only until their switch says "enforce".
        services.AddSingleton(provider => new TenantIsolationChecks(TenantIsolationChecks.Enforces(configuration[TenantIsolationChecks.WriteGuardKey]),
            TenantIsolationChecks.Enforces(configuration[TenantIsolationChecks.ScopeRequiredKey]), provider.GetService<Microsoft.Extensions.Logging.ILogger<TenantIsolationChecks>>()));
        services.AddHostedService<TenantIsolationChecksReport>();
        services.AddSingleton(provider => new TenantQuotas(TenantIsolationChecks.Enforces(configuration[TenantQuotas.SwitchKey]),
            provider.GetRequiredService<TimeProvider>(), provider.GetService<Microsoft.Extensions.Logging.ILogger<TenantQuotas>>()));
        services.AddSingleton<PanelRequestPlaces>();
        services.AddScoped<PanelRequestShare>();
        services.AddSingleton<OwnWebhookAddresses>();
        services.AddScoped(provider => new TenantQueryScope(enforced, provider.GetService<ITenantContextAccessor>(), provider.GetRequiredService<TenantIsolationChecks>(), provider.GetRequiredService<TenantQuotas>()));
        services.AddHostedService(provider => new TenantQueryFilterStartup(enforced, provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<TenantQueryFilterStartup>>()));
    }

    private static void AddPersistenceAndIdentity(IServiceCollection services, IConfiguration configuration, string connection, string keysRoot)
    {
        // ARC-011 F1: the tenant filter shadow (counts queries compiled without a TenantId condition; decides and changes nothing).
        // Default on; Database:TenantFilterShadow:Enabled=false adds no interceptor at all.
        var tenantFilterShadow = configuration.GetValue(TenantFilterShadow.SwitchKey, true);
        if (tenantFilterShadow)
        {
            services.AddSingleton<TenantFilterShadow>();
            services.AddHostedService<TenantFilterShadowStartup>();
        }
        var supportReads = new SupportView.ReadOnlyConnections();
        services.AddDbContext<AppDbContext>((provider, options) =>
        {
            options.UseNpgsql(connection, npgsql => npgsql.CommandTimeout(120));
            options.AddInterceptors(supportReads);
            if (tenantFilterShadow) options.AddInterceptors(provider.GetRequiredService<TenantFilterShadow>());
        });
        services.AddMemoryCache(options => options.SizeLimit = 10_000);
        // Offer write model: one per container, its switches read from this configuration (MarketplaceSync:OfferWriteModel:*), logging as
        // OfferWriteShadowStartup (which writes its counters every five minutes); the paths read it through their context (OfferWriteModel.Of).
        services.AddSingleton(provider => OfferWriteModel.ForConfiguration(configuration, provider.GetService<Microsoft.Extensions.Logging.ILogger<OfferWriteShadowStartup>>()));
        services.AddHostedService<OfferWriteShadowStartup>();
        // Write gates (ARC-012): the record of every gate decision (own check AND WritePermission), one per container, logging as
        // WriteGateLogStartup (which writes its five-minute line); the deciding paths read it through their context (WriteGateLog.Of).
        services.AddSingleton(provider => new WriteGateLog(provider.GetService<Microsoft.Extensions.Logging.ILogger<WriteGateLogStartup>>()));
        services.AddHostedService<WriteGateLogStartup>();
        // ARC-010 phase 3: the five-minute line of the shared reference read decisions (SharedReferenceReads).
        services.AddHostedService<SharedReferenceReadsLog>();
        // Phase F2: the switches of the write gates WritePermission decides, for the paths that read no configuration of their own
        // (the outbox reads them through its context: WriteGateSwitches.Of).
        services.AddSingleton(new WriteGateSwitches(configuration));
        services.AddIdentityCore<ApplicationUser>(options =>
        {
            options.Password.RequiredLength = 15; options.Password.RequiredUniqueChars = 4;
            options.Password.RequireDigit = true; options.Password.RequireLowercase = true;
            options.Password.RequireUppercase = true; options.Password.RequireNonAlphanumeric = true;
            // Account-wide ceiling for guesses spread over many networks, kept across restarts; one network is stopped
            // much earlier by the API's SignInThrottle (five failures). Reaching it does not lock the account for
            // everybody: the API still lets in signed-in sessions, networks the account recently signed in from and
            // networks that have not failed for it (PasswordCheck.IsBlockedAsync).
            options.Lockout.MaxFailedAccessAttempts = 30; options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
            options.User.RequireUniqueEmail = true;
        }).AddEntityFrameworkStores<AppDbContext>().AddDefaultTokenProviders();
        var dataProtection = services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(keysRoot)).SetApplicationName("MarketplaceHub");
        var certificatePath = configuration["DataProtection:CertificatePath"];
        if (!string.IsNullOrWhiteSpace(certificatePath))
        {
            var certificatePassword = RequiredSecret(configuration, "DataProtection:CertificatePassword");
            var certificate = X509CertificateLoader.LoadPkcs12FromFile(certificatePath, certificatePassword, X509KeyStorageFlags.EphemeralKeySet);
            dataProtection.ProtectKeysWithCertificate(certificate);
        }
        else if (!string.Equals(configuration["MARKETPLACEHUB_ENVIRONMENT"], "PILOT_LOCAL", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("A Data Protection key-encryption certificate is required outside PILOT_LOCAL.");
        }
    }

    private static void AddPlatformServices(IServiceCollection services, IConfiguration configuration, string connection, byte[] credentialKey)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(new TokenHasher(credentialKey));
        services.AddSingleton<TotpService>();
        // The API's security reads and writes on the request's context (ARC-004): the workspace MFA switch, the sign-in
        // device history behind the new sign-in notice, and the refused user-change record.
        services.AddScoped<TenantSecurityPolicy>();
        services.AddScoped<SignInDeviceHistory>();
        services.AddScoped<UserChangeRefusalLog>();
        services.AddSingleton<JobErrorMask>();
        services.AddScoped<IJobLeaseService, JobLeaseService>();
        // Queue phase 4 (Worker:Resilience:*): the retry spread and the shared circuits (the lease writes' own pool is the
        // worker's only: AddLeaseControlDatabase).
        var resilience = Jobs.QueueResilienceSettings.From(configuration);
        MarketplaceHub.Domain.JobRetryPolicy.UseWideJitter(resilience.WideRetryJitter);
        if (resilience.SharedCircuits)
            services.AddSingleton<ISharedCircuitStore>(provider => new PostgresSharedCircuitStore(Npgsql.NpgsqlDataSource.Create(PostgresSharedCircuitStore.ConnectionStringFor(connection)), provider.GetRequiredService<TimeProvider>(),
                provider.GetService<Microsoft.Extensions.Logging.ILogger<PostgresSharedCircuitStore>>()));
        services.AddScoped<JobRetentionService>();
        services.AddScoped<OperationalIssueRetentionService>();
        services.AddScoped<OperationalIssueSync>();
        services.AddScoped<TenantLifecycleService>();
        services.AddScoped<TenantHealthReader>();
        services.AddScoped<PlatformTenantService>();
        services.AddScoped<PlatformTenantOwnerService>();
        services.AddScoped<PlatformTenantNoticeService>();
        services.AddScoped<PlatformTenantStoreDay>();
        services.AddSingleton<PlatformTenantProblemCounts>();
        services.AddScoped<SupportSessionService>();
        services.AddScoped<SupportSettingChanges>();
        services.AddScoped<TenantDeletionService>();
        services.AddScoped<TenantExport>();
        services.AddScoped<WorkspacePackageService>();
        services.AddScoped<PlatformContact>();
        services.AddScoped<TenantReopeningService>();
        services.AddScoped<FirstSendService>();
        services.AddScoped<IFirstSendService>(provider => provider.GetRequiredService<FirstSendService>());
        services.AddScoped<ConnectionOpeningService>();
        services.AddScoped<ConnectedStoreCatchUp>();
        services.AddScoped<IOperationalIssueService, OperationalIssueService>();
        services.AddScoped<IOperationalProblemService, OperationalProblemService>();
        services.AddScoped<IJobOperationsService, JobOperationsService>();
        services.AddScoped<IPriceStockSendLogService, PriceStockSendLogService>();
        services.AddScoped<IMarketplaceComparisonService, MarketplaceComparisonService>();
        services.AddScoped<IJobChangesService, JobChangesService>();
        services.AddScoped<IJobReadRecordsService, JobReadRecordsService>();
        services.AddScoped<IProductActivityService, ProductActivityService>();
        services.AddScoped<IDashboardReadService, DashboardReadService>();
        // What the API's health checks, quarantine pages, settings and lookups read and write on the request's context (ARC-004).
        services.AddScoped<ApiHealthProbes>();
        services.AddScoped<DashboardIntegrationMatrixReader>();
        services.AddScoped<JobAcknowledgementService>();
        services.AddScoped<OrderQuarantineService>();
        services.AddScoped<ReturnQuarantineService>();
        services.AddScoped<TenantSettingStore>();
        services.AddScoped<CatalogLookupQueryService>();
        services.AddScoped<MarketplaceLookupQueryService>();
        services.AddScoped<ConnectionAuditTrail>();
        services.AddScoped<StoreClaims>();
        services.AddScoped<LeftoverSweep>();
        services.AddScoped<ApiIdempotencySweep>();
        services.AddScoped<ReturnEvidenceStore>();
        services.AddScoped<WebhookRouteLookup>();
        services.AddScoped<OperationsRealtimeOutbox>();
        services.AddScoped<OperationsSessionCheck>();
        services.AddScoped<ConnectionDeleteCleanup>();
        services.AddScoped<ProductMediaWriteService>();
        services.AddScoped<InvoiceWorkspaceWriteService>();
        services.AddScoped<InvoiceDocumentUploadService>();
        services.AddScoped<InvoiceDocumentReadService>();
        services.AddScoped<ManualOrderInvoiceDocumentService>();
        services.AddScoped<IAttentionNoticeService, AttentionNoticeService>();
        services.AddScoped<IPanelNotificationService, PanelNotificationService>();
    }

    private static void AddCatalogAndReportServices(IServiceCollection services)
    {
        // Admin Paneli › Sunucu › Yedek: the owner's OAuth client and Drive authorization (API), the copy (worker).
        // Google's resumable upload answers 308 without a Location, so redirects are never followed.
        services.AddHttpClient(Backups.GoogleDriveApi.HttpClientName, client => client.Timeout = TimeSpan.FromMinutes(5))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(10) });
        services.AddSingleton<Backups.IGoogleDriveApi, Backups.GoogleDriveApi>();
        services.AddScoped<Backups.OffsiteBackupSettingsService>();
        services.AddScoped<HostWorkspace>();
        // The sales reports already worked out, kept in this process's memory (ReportCache).
        services.AddSingleton<ReportCache>();
        services.AddScoped<IReportsService, ReportsService>();
        services.AddScoped<IPayoutsService, PayoutsService>();
        services.AddScoped<IScheduledJobProducer, ScheduledJobProducer>();
        services.AddSingleton<CursorCodec>();
        // Serves entries only in a process that runs CategoryRequirementsChangeListener (the API).
        services.AddSingleton<CategoryRequirementsCache>();
        services.AddSingleton<WebhookStatusCache>();
        services.AddScoped<ICatalogService, CatalogService>();
        services.AddScoped<IVariantCostService, VariantCostService>();
        // The "Platformlarda Güncelle" summary (read only) and its marketplace values (MarketplaceKnownListingValueStore).
        services.AddScoped<IProductUpdatePreviewService, ProductUpdatePreviewService>();
        services.AddScoped<IPublicationReadinessService, PublicationReadinessService>();
        services.AddScoped<IMarketplaceKnownListingValues, MarketplaceKnownListingValuesReader>();
        services.AddScoped<IShopifyOrderCsvImportService, ShopifyOrderCsvImportService>();
        services.AddScoped<ICommissionTariffService, CommissionTariffService>();
        services.AddScoped<IPromotionOfferService, PromotionOfferService>();
        services.AddScoped<IAdReportService, AdReportService>();
        services.AddScoped<IProductTransferService, ProductTransferService>();
        services.AddScoped<ISaleStatusService, SaleStatusService>();
        services.AddScoped<IInventoryService, InventoryService>();
        services.AddScoped<IVariantBulkWriteService, VariantBulkWriteService>();
        services.AddScoped<IFullStockReconcileService, FullStockReconcileService>();
        services.AddScoped<IPriceStockMonitorService, PriceStockMonitorService>();
        services.AddScoped<ILostLinkLookupService, LostLinkLookupService>();
        services.AddScoped<IWritePermissionService, WritePermissionService>();
        services.AddScoped<IApiHealthSignalsService, ApiHealthSignalsService>();
        services.AddScoped<IReferenceDataService, ReferenceDataService>();
    }

    private static void AddMarketplaceAdapters(IServiceCollection services, IConfiguration configuration, string connection)
    {
        services.Configure<TrendyolOptions>(configuration.GetSection(TrendyolOptions.SectionName));
        services.Configure<ShopifyOptions>(configuration.GetSection(ShopifyOptions.SectionName));
        services.Configure<HepsiburadaOptions>(configuration.GetSection(HepsiburadaOptions.SectionName));
        services.Configure<N11Options>(configuration.GetSection(N11Options.SectionName));
        services.Configure<PazaramaOptions>(configuration.GetSection(PazaramaOptions.SectionName));
        services.Configure<PttAvmOptions>(configuration.GetSection(PttAvmOptions.SectionName));
        services.AddSingleton<ISharedRateLimiter>(_ => new PostgresSharedRateLimiter(Npgsql.NpgsqlDataSource.Create(ForSharedRateLimiter(connection))));
        services.AddSingleton<TrendyolResilienceState>();
        services.AddTransient<TrendyolResilienceHandler>();
        services.AddHttpClient("Trendyol", client => client.Timeout = Timeout.InfiniteTimeSpan)
            .AddHttpMessageHandler<TrendyolResilienceHandler>()
            .AddHttpMessageHandler(() => new MarketplaceHub.Infrastructure.Telemetry.MarketplaceRequestMetricsHandler("Trendyol"))
            .ConfigurePrimaryHttpMessageHandler(MarketplaceRedirectHandler.Create);
        services.AddScoped<TrendyolAuthenticationHandler>();
        services.AddScoped<TrendyolHttpClient>();
        services.AddSingleton<MarketplaceCircuitBreakerState>();
        services.AddTransient<MarketplaceCircuitBreakerHandler>();
        services.AddHttpClient("Shopify", client => client.Timeout = TimeSpan.FromSeconds(45))
            .AddHttpMessageHandler<MarketplaceCircuitBreakerHandler>()
            .AddHttpMessageHandler(() => new MarketplaceHub.Infrastructure.Telemetry.MarketplaceRequestMetricsHandler("Shopify"))
            .ConfigurePrimaryHttpMessageHandler(MarketplaceRedirectHandler.Create);
        services.AddSingleton<ShopifyTokenCache>();
        services.AddScoped<ShopifyAuthenticationHandler>();
        services.AddScoped<ShopifyHttpClient>();
        services.AddScoped<ShopifyWebhookVerifier>();
        services.AddSingleton<HepsiburadaCatalogShare>();
        services.AddSingleton<HepsiburadaAddress>();
        services.AddSingleton<HepsiburadaCatalogPlaces>();
        services.AddTransient<HepsiburadaRateLimitHandler>();
        services.AddHttpClient("Hepsiburada", client => client.Timeout = Timeout.InfiniteTimeSpan)
            .AddHttpMessageHandler<MarketplaceCircuitBreakerHandler>()
            .AddHttpMessageHandler<HepsiburadaRateLimitHandler>()
            .AddHttpMessageHandler(() => new MarketplaceHub.Infrastructure.Telemetry.MarketplaceRequestMetricsHandler("Hepsiburada"))
            .ConfigurePrimaryHttpMessageHandler(MarketplaceRedirectHandler.Create);
        services.AddScoped<HepsiburadaAuthenticationHandler>();
        services.AddScoped<HepsiburadaListingPageSizes>();
        services.AddScoped<HepsiburadaHttpClient>();
        services.AddScoped<HepsiburadaListingPageProbe>();
        services.AddScoped<StoreOrderCostsService>();
        services.AddScoped<StoreCostFiguresService>();
        services.AddTransient<N11RateLimitHandler>();
        services.AddHttpClient("N11", client => client.Timeout = Timeout.InfiniteTimeSpan)
            .AddHttpMessageHandler<MarketplaceCircuitBreakerHandler>()
            .AddHttpMessageHandler<N11RateLimitHandler>()
            .AddHttpMessageHandler(() => new MarketplaceHub.Infrastructure.Telemetry.MarketplaceRequestMetricsHandler("N11"))
            .ConfigurePrimaryHttpMessageHandler(MarketplaceRedirectHandler.Create);
        services.AddScoped<N11AuthenticationHandler>();
        services.AddScoped<N11HttpClient>();
        services.AddSingleton<PazaramaTokenCache>();
        services.AddTransient<PazaramaRateLimitHandler>();
        services.AddHttpClient(PazaramaHttpClient.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .AddHttpMessageHandler<MarketplaceCircuitBreakerHandler>()
            .AddHttpMessageHandler<PazaramaRateLimitHandler>()
            .AddHttpMessageHandler(() => new MarketplaceHub.Infrastructure.Telemetry.MarketplaceRequestMetricsHandler("Pazarama"))
            .ConfigurePrimaryHttpMessageHandler(MarketplaceRedirectHandler.Create);
        services.AddScoped<PazaramaAuthenticationHandler>();
        services.AddScoped<PazaramaHttpClient>();
        services.AddTransient<PttAvmRateLimitHandler>();
        services.AddHttpClient(PttAvmHttpClient.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .AddHttpMessageHandler<MarketplaceCircuitBreakerHandler>()
            .AddHttpMessageHandler<PttAvmRateLimitHandler>()
            .AddHttpMessageHandler(() => new MarketplaceHub.Infrastructure.Telemetry.MarketplaceRequestMetricsHandler("PttAvm"))
            .ConfigurePrimaryHttpMessageHandler(MarketplaceRedirectHandler.Create);
        services.AddScoped<PttAvmAuthenticationHandler>();
        services.AddScoped<PttAvmHttpClient>();
        // The owner's REST read probe (PttAvmRestReadProbe): the shared PTT AVM read quota, but not the SOAP client's circuit,
        // so a refused REST call never opens the circuit the SOAP reads and writes go through.
        services.AddHttpClient(PttAvmRestReadProbe.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .AddHttpMessageHandler<PttAvmRateLimitHandler>()
            .AddHttpMessageHandler(() => new MarketplaceHub.Infrastructure.Telemetry.MarketplaceRequestMetricsHandler("PttAvmRest"))
            .ConfigurePrimaryHttpMessageHandler(MarketplaceRedirectHandler.Create);
        services.AddScoped<PttAvmRestReadProbe>();
    }

    private static void AddMarketplacePortsAndJobs(IServiceCollection services)
    {
        services.AddScoped<MarketplacePortRouter>();
        services.AddScoped<IConnectionPort>(provider => provider.GetRequiredService<MarketplacePortRouter>());
        services.AddScoped<IReferenceDataPort>(provider => provider.GetRequiredService<MarketplacePortRouter>());
        services.AddScoped<IProductPort>(provider => provider.GetRequiredService<MarketplacePortRouter>());
        services.AddScoped<IProductVisualLookupPort>(provider => provider.GetRequiredService<MarketplacePortRouter>());
        services.AddScoped<IReturnAuditPort>(provider => provider.GetRequiredService<MarketplacePortRouter>());
        services.AddScoped<IReturnAuditReader, ReturnAuditReader>();
        services.AddScoped<IInventoryPricePort>(provider => provider.GetRequiredService<MarketplacePortRouter>());
        services.AddScoped<IOrderPort>(provider => provider.GetRequiredService<MarketplacePortRouter>());
        services.AddScoped<IOrderPackageReadPort>(provider => provider.GetRequiredService<MarketplacePortRouter>());
        services.AddScoped<IWebhookRegistrationPort>(provider => provider.GetRequiredService<MarketplacePortRouter>());
        services.AddScoped<IInstantNotificationService, InstantNotificationService>();
        services.AddScoped<IQueueHealthService, QueueHealthService>();
        services.AddScoped<ExternalEffectSweep>();
        services.AddScoped<IReturnPort>(provider => provider.GetRequiredService<MarketplacePortRouter>());
        services.AddScoped<IQuestionPort>(provider => provider.GetRequiredService<MarketplacePortRouter>());
        services.AddScoped<IHepsiburadaInvoiceStatusPort>(provider => provider.GetRequiredService<MarketplacePortRouter>());
        services.AddScoped<TrendyolWebhookVerifier>();
        services.AddScoped<HepsiburadaWebhookVerifier>();
        services.AddScoped<IWebhookVerifier, MarketplaceWebhookVerifier>();
        services.AddScoped<IMarketplaceConnectionService, MarketplaceConnectionService>();
        services.AddScoped<ConnectionCredentialSave>();
        services.AddScoped<OperationalDataMaintenanceService>();
        services.AddScoped<IOperationalDataMaintenanceService>(provider => provider.GetRequiredService<OperationalDataMaintenanceService>());
        services.AddScoped<IPanelFactoryResetService, PanelFactoryResetService>();
        services.AddScoped<IMarketplaceSalesService, MarketplaceSalesService>();
        services.AddScoped<IManualResendService, ManualResendService>();
        services.AddScoped<IMarketplaceQuestionService, MarketplaceQuestionService>();
        services.AddSingleton<WebhookWrongTokenSignal>();
        services.AddScoped<MarketplaceWebhookService>();
        services.AddScoped<IMarketplaceWebhookService, TenantScopedWebhookService>();
        services.AddScoped<IJobHandler, MarketplaceHub.Infrastructure.Jobs.Handlers.QuestionSyncJobHandler>();
        services.AddScoped<ITrendyolFinancePort>(provider => provider.GetRequiredService<TrendyolHttpClient>());
        services.AddScoped<IJobHandler, MarketplaceHub.Infrastructure.Jobs.Handlers.TrendyolFinanceSyncJobHandler>();
        services.AddScoped<IJobHandler, MarketplaceHub.Infrastructure.Jobs.Handlers.PazaramaFinanceSyncJobHandler>();
        services.AddScoped<IJobHandler, MarketplaceHub.Infrastructure.Jobs.Handlers.N11SettlementSyncJobHandler>();
        services.AddScoped<IJobHandler, MarketplaceHub.Infrastructure.Jobs.Handlers.HepsiburadaFinanceSyncJobHandler>();
        services.AddScoped<IHepsiburadaFinancePort>(provider => provider.GetRequiredService<MarketplaceHub.Infrastructure.Adapters.Hepsiburada.HepsiburadaHttpClient>());
        services.AddScoped<IN11SettlementPort>(provider => provider.GetRequiredService<MarketplaceHub.Infrastructure.Adapters.N11.N11HttpClient>());
        services.AddScoped<IJobHandler, MarketplaceHub.Infrastructure.Jobs.Handlers.ConnectionFullResetJobHandler>();
        // A bulk return decision's returns, one job each (POST /returns/bulk-actions).
        services.AddScoped<IJobHandler, MarketplaceHub.Infrastructure.Jobs.Handlers.ReturnBulkActionJobHandler>();
        services.AddScoped<IReturnBulkActionService, ReturnBulkActionService>();
        services.AddScoped<IBackgroundRunService, BackgroundRunService>();
        services.AddSingleton<IInvoiceRunService, InvoiceRunService>();
        services.AddScoped<IMarketplaceJobProcessor, MarketplaceJobProcessor>();
    }

    private static void AddInvoicingServices(IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<TrendyolEFaturamOptions>(configuration.GetSection(TrendyolEFaturamOptions.SectionName));
        services.AddHttpClient("TrendyolEFaturam", client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(MarketplaceRedirectHandler.Create);
        services.AddHttpClient("TrendyolEFaturamDocument", client => client.Timeout = Timeout.InfiniteTimeSpan).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = SafeRemoteDocumentDownloader.ConnectPublicOnlyAsync
        });
        services.AddScoped<SafeRemoteDocumentDownloader>();
        services.AddScoped<TrendyolEFaturamAuthenticationHandler>();
        services.AddSingleton<TrendyolEFaturamTokenCache>();
        services.AddSingleton<TrendyolEFaturamTaxpayerCache>();
        services.AddScoped<TrendyolEFaturamHttpClient>();
        services.AddScoped<IInvoiceProviderPort>(provider => provider.GetRequiredService<TrendyolEFaturamHttpClient>());
        services.AddScoped<IInvoiceMarketplacePort>(provider => provider.GetRequiredService<MarketplacePortRouter>());
        services.AddScoped<IOrderFinancePort>(provider => provider.GetRequiredService<MarketplacePortRouter>());
        services.AddScoped<IInvoicingBillingService, InvoicingBillingService>();
        services.AddScoped<IInvoicingJobProcessor, InvoicingJobProcessor>();
        services.AddScoped<IInvoiceInlineRunner, InvoiceInlineRunner>();
        services.AddScoped<IConnectionTestInlineRunner, ConnectionTestInlineRunner>();
        services.AddScoped<IInstantOrderReadRunner, InstantOrderReadRunner>();
    }

    private static void AddFilesAndBootstrap(IServiceCollection services, IConfiguration configuration, string filesRoot)
    {
        services.AddSingleton<IPrivateFileStorage>(new PrivateFileStorage(filesRoot));
        services.AddSingleton(provider => new ProductMediaRenditions(filesRoot, provider.GetService<Microsoft.Extensions.Logging.ILogger<ProductMediaRenditions>>()));
        // The picture archive (ProductMediaArchiveService): its files beside the tenant's other private files, read through the
        // public-only client with one connection per host, no redirects followed by the handler and no decompression (the
        // bytes are kept exactly as served).
        services.AddSingleton(new ProductMediaArchiveStore(filesRoot, configuration["OffsiteBackup:BackupRoot"] ?? "/var/lib/marketplacehub/backups"));
        services.AddSingleton(ProductMediaArchiveOptions.From(configuration));
        services.AddHttpClient(HttpProductMediaSource.ClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; RavenciaMediaArchive/1.0)");
        }).ConfigurePrimaryHttpMessageHandler(() =>
        {
            var handler = PublicNetwork.Handler();
            handler.MaxConnectionsPerServer = 1;
            return handler;
        });
        services.AddScoped<IProductMediaSource, HttpProductMediaSource>();
        services.AddScoped<ProductMediaArchiveService>();
        services.AddScoped<ProductMediaArchiveJobRunner>();
        services.Configure<BootstrapOptions>(configuration.GetSection("Bootstrap"));
        services.AddScoped<BootstrapService>();
        services.Configure<LocalDevelopmentSeedOptions>(configuration.GetSection("LocalDevelopmentSeed"));
        services.AddScoped<LocalDevelopmentSeedService>();
    }

    // The classes behind the IInvoicingBillingService facade (registered in AddInvoicingServices), scoped like it: one scope
    // builds one of each over the scope's AppDbContext, TimeProvider and ports, and the facade receives them. The two
    // protectors are keyed by their purpose, one per scope as the facade made them before. Registered last so the positions
    // of the earlier registrations stay as they were.
    private static void AddInvoicingBillingClasses(IServiceCollection services)
    {
        services.AddKeyedScoped(InvoicingBillingService.TaxIdentityProtectorPurpose, CreateInvoiceProtector);
        services.AddKeyedScoped(InvoicingBillingService.PartySnapshotProtectorPurpose, CreateInvoiceProtector);
        services.AddScoped<InvoiceLineResolver>();
        services.AddScoped<InvoiceJobCommands>();
        services.AddScoped<InvoiceLinkRevocationService>();
        services.AddScoped<InvoiceRecipientReads>();
        services.AddScoped<InvoiceWorkspaceReader>();
        services.AddScoped(provider => new InvoiceReviewMarkService(provider.GetRequiredService<AppDbContext>(), provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<InvoiceWorkspaceReader>().ReviewCandidatesAsync));
        services.AddScoped<InvoiceReturnMoveService>();
        services.AddScoped<InvoiceDraftService>();
        services.AddScoped<InvoiceWorkspaceWorkflow>();
        services.AddScoped<InvoiceOwnerStatements>();
        services.AddScoped<InvoiceOldInvoiceAdoption>();
    }

    private static IDataProtector CreateInvoiceProtector(IServiceProvider provider, object? purpose) =>
        provider.GetRequiredService<IDataProtectionProvider>().CreateProtector((string)purpose!);

    // The classes behind the ICatalogService facade (registered in AddCatalogAndReportServices), scoped like it: one scope
    // builds one of each over the scope's AppDbContext, TimeProvider and cursor codec, the shared IMemoryCache and
    // CategoryRequirementsCache singletons and the facade's ILogger<CatalogService>, and the facade receives them. The list and
    // the editor read share the scope's ProductViewBuilder. Registered after the invoicing classes so earlier positions stay.
    private static void AddCatalogClasses(IServiceCollection services)
    {
        services.AddScoped<ProductViewBuilder>();
        services.AddScoped<CatalogTaxonomyService>();
        services.AddScoped<CatalogPublicationService>();
        services.AddScoped<ProductDeleteService>();
        services.AddScoped<ProductMarketplaceCodesService>();
        services.AddScoped<CatalogBulkEditService>();
        services.AddScoped<CatalogProductQueryService>();
        services.AddScoped<ProductTagService>();
        services.AddScoped<ProductEditorReadService>();
        services.AddScoped<IProductViewsReader>(provider => provider.GetRequiredService<ProductEditorReadService>());
        services.AddScoped<ProductEditorSaveService>();
        services.AddScoped<ProductBulkAttributeService>();
        services.AddScoped<ProductBulkFieldPreviewService>();
    }

    // The classes the IInvoicingJobProcessor (registered in AddInvoicingServices) used to build: its due scan and the scan's
    // refused-and-replaced watch scoped like the processor (one a scope), and the follow-up jobs transient, so the due scan, the
    // submission, the document, the status read and the cancellation each hold their own. All over the scope's AppDbContext, TimeProvider
    // and configuration; the stage probe runs the scope's own submission, status read and document jobs.
    // Registered after the catalog classes so earlier positions stay.
    private static void AddInvoicingJobClasses(IServiceCollection services)
    {
        services.AddTransient<InvoiceFollowUpJobs>();
        services.AddScoped<InvoiceRejectedReplacementWatch>();
        services.AddScoped<InvoiceDueScan>();
        services.AddScoped<ManualOrderInvoiceDelivery>();
        services.AddScoped<InvoiceDeliveryConfirmation>();
        services.AddScoped<InvoiceDeliverySend>();
        services.AddScoped<MarketplaceInvoiceDelivery>();
        services.AddScoped<InvoiceReconcileJob>();
        services.AddScoped<InvoiceCancellationJob>();
        services.AddScoped<InvoiceSubmissionJob>();
        services.AddScoped<InvoiceDocumentFetchJob>();
        services.AddScoped<InvoiceStageProbeJob>();
    }

    // Queue phase 4, item 3: the worker's lease writes on a pool of their own (LeaseControlDatabase), registered by the worker
    // only and only with Worker:Resilience:LeaseControlPool on; the API never opens it.
    public static IServiceCollection AddLeaseControlDatabase(this IServiceCollection services, IConfiguration configuration)
    {
        if (!Jobs.QueueResilienceSettings.From(configuration).LeaseControlPool) return services;
        var connection = WithMaxPoolSize(WithoutJit(RequiredSecret(configuration, "ConnectionStrings:AppDb")), configuration["Database:MaxPoolSize"]);
        services.AddSingleton(provider => new LeaseControlDatabase(
            new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(LeaseControlDatabase.ConnectionStringFor(connection), npgsql => npgsql.CommandTimeout(30)).Options,
            provider.GetRequiredService<TokenHasher>(), provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<JobErrorMask>(),
            provider.GetRequiredService<TenantQuotas>(), provider.GetService<Microsoft.Extensions.Logging.ILogger<JobLeaseService>>()));
        return services;
    }

    // Phone notifications (the worker): the clients keep their connections and signed tokens between passes, the sender is a pass's.
    public static IServiceCollection AddPushSender(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddApnsKey(configuration);
        services.AddSingleton<Push.ApnsClients>();
        services.AddScoped<Push.PushSender>();
        return services;
    }

    // The installation's APNs key (Push:Apns): the worker signs with it, the API only answers whether there is one.
    public static IServiceCollection AddApnsKey(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<Push.ApnsOptions>(configuration.GetSection(Push.ApnsOptions.SectionName));
        services.AddSingleton<Push.ApnsKey>();
        services.AddHostedService<Push.ApnsKeyCheck>();
        return services;
    }

    // The app's own secrets the deploy files hand over as files (Compose: <Section>__<Key>_FILE: /run/secrets/...;
    // FileBackedSecretsTests holds this list and deploy/ to each other). Only these: an environment carries *_FILE variables
    // that are not the app's (SSL_CERT_FILE, NIX_SSL_CERT_FILE, OpenSSL's and fontconfig's), and a proxy's 172 KB CA bundle in
    // SSL_CERT_FILE stopped the API from starting as an oversized "secret" (cloud session, 20 Dec 2026).
    internal static readonly IReadOnlyList<string> FileBackedSecrets =
        ["ConnectionStrings:AppDb", "Security:CredentialKey", "DataProtection:CertificatePassword", "Alerts:HostSyncToken", "Bootstrap:OwnerPassword"];

    // A secret named by its _FILE key is read from that file; a named file that is missing, empty or over 64 KB stops the start.
    public static void ApplyFileBackedSecrets(IConfigurationBuilder builder)
    {
        var snapshot = builder.Build();
        foreach (var key in FileBackedSecrets)
        {
            var fileKey = $"{key}_FILE";
            if (snapshot[fileKey] is not { } file || string.IsNullOrWhiteSpace(file)) continue;
            var path = Path.GetFullPath(file);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length is 0 or > 65_536) throw new InvalidOperationException($"Secret file for {fileKey} is missing or invalid.");
            builder.AddInMemoryCollection(new Dictionary<string, string?> { [key] = File.ReadAllText(path).Trim() });
        }
    }

    // PostgreSQL's JIT compiles a big query before running it. The panel's queries are small reads that finish in
    // milliseconds, but a wide one passes the JIT cost threshold: the 16-tab order summary took 12.5 s with JIT and 49 ms
    // without it (live, 21 Oct 2026). The session setting is sent with every connection; one already set is kept.
    internal static string WithoutJit(string connection)
    {
        var builder = new Npgsql.NpgsqlConnectionStringBuilder(connection);
        if (builder.Options?.Contains("jit", StringComparison.OrdinalIgnoreCase) == true) return connection;
        builder.Options = string.IsNullOrWhiteSpace(builder.Options) ? "-c jit=off" : $"{builder.Options} -c jit=off";
        return builder.ConnectionString;
    }

    // The API and the Worker read the same connection file (Maximum Pool Size=25). The Worker needs a bigger pool
    // (WorkerLanes.RequiredPoolSize: two connections per lane slot plus its loops), so its appsettings.json sets
    // Database:MaxPoolSize, which replaces the file's value in that process only. Absent or invalid: unchanged.
    internal static string WithMaxPoolSize(string connection, string? maxPoolSize)
    {
        if (!int.TryParse(maxPoolSize, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var size) || size <= 0) return connection;
        return WithPoolLimit(connection, size);
    }

    // The shared rate limiter runs one short function call per request on its own NpgsqlDataSource, a pool separate
    // from EF's. A few connections are enough; uncapped it could take as many as the main pool from max_connections.
    internal const int SharedRateLimiterMaxPoolSize = 5;

    internal static string ForSharedRateLimiter(string connection) => WithPoolLimit(connection, SharedRateLimiterMaxPoolSize);

    private static string WithPoolLimit(string connection, int maxPoolSize)
    {
        var builder = new Npgsql.NpgsqlConnectionStringBuilder(connection);
        builder.MinPoolSize = Math.Min(builder.MinPoolSize, maxPoolSize);
        builder.MaxPoolSize = maxPoolSize;
        return builder.ConnectionString;
    }

    private static string RequiredSecret(IConfiguration configuration, string key) =>
        configuration[key] is { Length: > 0 } value ? value : throw new InvalidOperationException($"Required secret configuration '{key}' is missing.");
}
