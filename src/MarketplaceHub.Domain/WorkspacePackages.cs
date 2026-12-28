namespace MarketplaceHub.Domain;

// What a workspace may use at most (tenant plan 5.1). A ceiling, not a promise: the workspaces share the pool. Stores: marketplace stores it
// may connect; Products: colour cards; StorageGb: its files on the disk; Jobs: its jobs running at once; CatalogRequests: its share of the
// Hepsiburada catalogue requests a minute; PanelRequests: its panel requests answered at once; QuerySeconds: how long one screen query may run.
public sealed record WorkspaceLimits(int Stores, int Products, int Users, int StorageGb, int Jobs, int CatalogRequests, int PanelRequests, int QuerySeconds);

// The limits given to one workspace alone; null: its package's.
public sealed record WorkspaceLimitOverrides(int? Stores, int? Products, int? Users, int? StorageGb, int? Jobs, int? CatalogRequests, int? PanelRequests, int? QuerySeconds)
{
    public static readonly WorkspaceLimitOverrides None = new(null, null, null, null, null, null, null, null);

    public WorkspaceLimits Over(WorkspaceLimits package) => new(Stores ?? package.Stores, Products ?? package.Products, Users ?? package.Users, StorageGb ?? package.StorageGb,
        Jobs ?? package.Jobs, CatalogRequests ?? package.CatalogRequests, PanelRequests ?? package.PanelRequests, QuerySeconds ?? package.QuerySeconds);
}

// One of the installation's packages; the platform administrator changes its name and its limits. The first by Position is the one a
// workspace without a package of its own runs with. The installation's own workspace (HostWorkspace) has none and no limit.
public sealed class WorkspacePackage : IConcurrencyVersioned
{
    public Guid Id { get; set; }
    public required string Name { get; set; }
    public int Position { get; set; }
    public int Stores { get; set; }
    public int Products { get; set; }
    public int Users { get; set; }
    public int StorageGb { get; set; }
    public int Jobs { get; set; }
    public int CatalogRequests { get; set; }
    public int PanelRequests { get; set; }
    public int QuerySeconds { get; set; }
    // How often Stok ve Fiyat Kontrolü reads every listing again (FullStockReconcilePolicy.Frequencies, never OFF: closing it is the workspace's own).
    public required string FullStockFrequency { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Version { get; set; }

    public WorkspaceLimits Limits
    {
        get => new(Stores, Products, Users, StorageGb, Jobs, CatalogRequests, PanelRequests, QuerySeconds);
        set => (Stores, Products, Users, StorageGb, Jobs, CatalogRequests, PanelRequests, QuerySeconds) = value;
    }
}

// How often a marketplace's read runs in the package's workspaces; no row: the application's default.
public sealed class WorkspacePackageCadence
{
    public Guid PackageId { get; set; }
    public required string PlatformCode { get; set; }
    public required string ResourceType { get; set; }
    public int IntervalSeconds { get; set; }
}

// A workspace's own limits; no row: all of its package's.
public sealed class TenantQuota
{
    public Guid TenantId { get; set; }
    public int? Stores { get; set; }
    public int? Products { get; set; }
    public int? Users { get; set; }
    public int? StorageGb { get; set; }
    public int? Jobs { get; set; }
    public int? CatalogRequests { get; set; }
    public int? PanelRequests { get; set; }
    public int? QuerySeconds { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public WorkspaceLimitOverrides Overrides
    {
        get => new(Stores, Products, Users, StorageGb, Jobs, CatalogRequests, PanelRequests, QuerySeconds);
        set => (Stores, Products, Users, StorageGb, Jobs, CatalogRequests, PanelRequests, QuerySeconds) = value;
    }
}
