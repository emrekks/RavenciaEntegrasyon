using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;

namespace MarketplaceHub.Application.Tests;

// One row of the write-permission matrix (ARC-012): the stored state every write gate of a connection reads. The defaults
// are a live connection with everything on, as the owner keeps them (30 Nov: external writes on).
internal sealed record GateState(
    string Platform,
    string Status = "ACTIVE",
    string Environment = "PRODUCTION",
    string? LastError = null,
    bool Global = true,
    bool InvoiceWrites = true,
    bool Switch = true,
    bool? Price = true,
    bool? Stock = true,
    bool? Manual = true,
    bool? Shipment = true,
    bool? Return = true,
    bool? CatchUp = true,
    bool Orders = false,
    int StockDelay = 0,
    string? Schedule = "DAILY",
    string? CycleMode = "DIFF",
    bool Capabilities = true,
    bool HepsiburadaBasic = true,
    bool Credential = true,
    string? OpenRun = null)
{
    // An open full-check run of the connection: "PAUSED" (a deep run), "PAUSED_HOURLY" (an hourly cycle) or "RUNNING".
    public FullStockReconcileRun? RunRow(Guid tenantId, Guid connectionId, DateTimeOffset at) => OpenRun is null ? null : new FullStockReconcileRun
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        Status = OpenRun == "RUNNING" ? FullStockReconcilePolicy.Running : FullStockReconcilePolicy.Paused,
        Cycle = OpenRun == "PAUSED_HOURLY" ? FullStockReconcileCycles.Hourly : null,
        Trigger = FullStockReconcilePolicy.ManualTrigger,
        RequestKey = $"write-permission:{Guid.NewGuid():N}",
        PlannedJson = "[]",
        BatchSize = 100,
        PausedAt = OpenRun == "RUNNING" ? null : at,
        PauseReason = OpenRun == "RUNNING" ? null : "Sahip duraklattı.",
        CreatedAt = at,
        UpdatedAt = at
    };

    public static readonly string[] Platforms = ["TRENDYOL", "HEPSIBURADA", "SHOPIFY", "N11", "PAZARAMA", "PTTAVM"];

    public const string StoreId = "store-wp";

    public string SettingsJson => Platform == "TRENDYOL"
        ? $$"""{"ExternalWritesEnabled":{{(Switch ? "true" : "false")}},"UserAgentIdentity":"{{StoreId}} - Ravencia"}"""
        : $$"""{"ExternalWritesEnabled":{{(Switch ? "true" : "false")}}}""";

    public string ApiVersion => Platform == "TRENDYOL" ? "V2" : "V1";

    public PlatformConnection Connection(Guid tenantId, Guid id) => new()
    {
        Id = id,
        TenantId = tenantId,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = Platform,
        Environment = Environment,
        DisplayName = Platform,
        ExternalStoreId = StoreId,
        Status = Status,
        ApiVersion = ApiVersion,
        SettingsJson = SettingsJson,
        LastErrorCode = LastError
    };

    public IEnumerable<ConnectionSyncPolicy> Policies(Guid tenantId, Guid connectionId)
    {
        ConnectionSyncPolicy Row(string resourceType, bool enabled, int interval = 0) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            ResourceType = resourceType,
            IntervalSeconds = interval,
            Enabled = enabled,
            UserDefined = true,
            Version = 1
        };
        if (Price is { } price) yield return Row(MarketplaceExternalWritePolicies.Price, price);
        if (Stock is { } stock) yield return Row(MarketplaceExternalWritePolicies.Stock, stock, StockDelay);
        if (Platform == "PTTAVM" && Manual is { } manual) yield return Row(MarketplaceExternalWritePolicies.Manual, manual);
        if (Shipment is { } shipment) yield return Row(MarketplaceExternalWritePolicies.Shipment, shipment);
        if (Return is { } returns) yield return Row(MarketplaceExternalWritePolicies.Return, returns);
        if (CatchUp is { } catchUp) yield return Row("STOCK_RECONCILE_SHORT", catchUp, 900);
        yield return Row("ORDERS", Orders, 120);
    }

    // Every write capability the gates ask for, verified for this connection's store, environment and API version.
    public IEnumerable<PlatformCapability> CapabilityRows(Guid tenantId, Guid connectionId)
    {
        if (!Capabilities) yield break;
        foreach (var code in new[] { MarketplaceCapabilities.PriceWrite, MarketplaceCapabilities.InventoryWrite, MarketplaceCapabilities.ProductWrite, MarketplaceCapabilities.PublicationRead, MarketplaceCapabilities.PublicationWrite, MarketplaceCapabilities.ShipmentWrite, MarketplaceCapabilities.ReturnWrite, InvoicingCapabilities.InvoiceDeliver })
            yield return new PlatformCapability
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connectionId,
                Code = code,
                SupportLevel = CapabilitySupportLevel.Supported,
                ApiVersion = ApiVersion,
                Environment = Environment,
                StoreScope = StoreId,
                SourceUrl = $"https://{CapabilityEvidencePolicy.OfficialDocumentationHost(Platform)}/docs",
                FixtureChecksum = new string('a', 64),
                VerifiedAt = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero)
            };
    }

    public FullStockReconcileSchedule? ScheduleRow(Guid tenantId, Guid connectionId, int hour = 3, int minute = 0) => Schedule is null ? null : new FullStockReconcileSchedule
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        Frequency = Schedule,
        Hour = hour,
        Minute = minute,
        DayOfWeek = 1,
        Mode = "FULL",
        CycleMode = FullStockReconcilePolicy.SubDaily(Schedule) ? CycleMode : null,
        UpdatedAt = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero)
    };

    public WriteGateSnapshot Snapshot()
    {
        var tenantId = Guid.CreateVersion7();
        var connectionId = Guid.CreateVersion7();
        return new(Connection(tenantId, connectionId), Global, InvoiceWrites, HepsiburadaBasic ? "BASIC" : null,
            Policies(tenantId, connectionId).ToList(), CapabilityRows(tenantId, connectionId).ToList(), ScheduleRow(tenantId, connectionId),
            OrderCursorExists: Orders, OrderFreshnessMaxWaitSeconds: 600, HasActiveCredential: Credential,
            OpenRun: RunRow(tenantId, connectionId, new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero)));
    }
}
