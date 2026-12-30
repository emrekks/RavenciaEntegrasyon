namespace MarketplaceHub.Infrastructure.Adapters.Hepsiburada;

public sealed class HepsiburadaOptions
{
    public const string SectionName = "Hepsiburada";
    // Keep non-production calls closed by default. Production compose explicitly
    // opts into the marketplace endpoints' documented HTTP Basic authentication.
    public string AuthenticationMode { get; init; } = "UNVERIFIED";
    public Uri StageOmsBaseAddress { get; init; } = new("https://oms-external-sit.hepsiburada.com/");
    public Uri StageTestOrderBaseAddress { get; init; } = new("https://oms-stub-external-sit.hepsiburada.com/");
    public Uri ProductionOmsBaseAddress { get; init; } = new("https://oms-external.hepsiburada.com/");
    public Uri StageListingBaseAddress { get; init; } = new("https://listing-external-sit.hepsiburada.com/");
    public Uri ProductionListingBaseAddress { get; init; } = new("https://listing-external.hepsiburada.com/");
    public Uri StageAskSellerBaseAddress { get; init; } = new("https://api-asktoseller-merchant-sit.hepsiburada.com/");
    public Uri ProductionAskSellerBaseAddress { get; init; } = new("https://api-asktoseller-merchant.hepsiburada.com/");
    public Uri StageCatalogBaseAddress { get; init; } = new("https://mpop-sit.hepsiburada.com/product/");
    // Hepsiburada's catalog guide says production endpoints are the SIT endpoint
    // with "-sit" removed. Deployments can override this for assigned hosts.
    public Uri? ProductionCatalogBaseAddress { get; init; } = new("https://mpop.hepsiburada.com/product/");
    // Muhasebe (finance) services; production is the SIT host without "-sit", as the finance guide says.
    public Uri StageFinanceBaseAddress { get; init; } = new("https://mpfinance-external-sit.hepsiburada.com/");
    public Uri ProductionFinanceBaseAddress { get; init; } = new("https://mpfinance-external.hepsiburada.com/");
    // The product update quota (100 a minute per IP, HepsiburadaRateLimitHandler): "shadow" only counts the requests, "enforce"
    // also holds back what is over it. Anything else counts only.
    public string ProductUpdateQuota { get; init; } = "shadow";
    internal static bool EnforcesProductUpdateQuota(string? value) => string.Equals(value?.Trim(), "enforce", StringComparison.OrdinalIgnoreCase);
    // How the catalog quota (180 a minute per IP) is handed out: "burst" as always, "even" one request every 0.4 s.
    public string CatalogPacing { get; init; } = "burst";
    internal static bool PacesCatalogEvenly(string? value) => string.Equals(value?.Trim(), "even", StringComparison.OrdinalIgnoreCase);
    // How the workspaces live off the one address (tenant plan 5.2): "on" lends them what the installation's own leaves unused, slows everybody
    // down for a while after Hepsiburada refused the address, and lets a category's field and value lists read for one serve the others
    // (HepsiburadaAddress, SharedReferenceReuse). "off", the default: every workspace keeps to its fixed share and reads its own.
    public const string CatalogSharingKey = SectionName + ":CatalogSharing";
    public string CatalogSharing { get; init; } = "off";
    internal static bool SharesCatalog(string? value) => string.Equals(value?.Trim(), "on", StringComparison.OrdinalIgnoreCase);
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);
    public int PageSize { get; init; } = 10;
    // The most listings a request of the unfiltered listing walk may ask for (1..100). What it asks is the size proven on
    // the connection (HepsiburadaListingPageSizes: 10 until the read probe proved more), so 100 here changes nothing by
    // itself; 10 keeps every walk at 10 whatever was proven.
    public int ListingPageSize { get; init; } = 100;
}
