namespace MarketplaceHub.Application;

/// <summary>
/// The stored upper-case platform codes (the value of ConnectionProfile.PlatformCode and of every JSON, database and
/// marketplace contract that carries one). A code is written here and nowhere else in the application layers, so a
/// misspelt literal is a compile error instead of a silently dead branch; the architecture test
/// PlatformCodeLiteralArchitectureTests only lets the number of raw code literals shrink.
/// </summary>
public static class PlatformCodes
{
    public const string Trendyol = "TRENDYOL";
    public const string Hepsiburada = "HEPSIBURADA";
    public const string N11 = "N11";
    public const string Pazarama = "PAZARAMA";
    public const string PttAvm = "PTTAVM";
    public const string Shopify = "SHOPIFY";

    /// <summary>The e-invoice provider connection: it is an integration, not a marketplace, so it has no profile.</summary>
    public const string TrendyolEFaturam = "TRENDYOL_EFATURAM";
}

/// <summary>
/// The one in-code table of what differs per marketplace as plain data (audit 2026-12-06, big job 8, phase F1). It is
/// code, not a database table: a platform's working numbers belong to its release. Only values a decision reads live
/// here; algorithms that differ (composers, adapters, history policies) stay with their platform. Every value is the one
/// the scattered branch it replaced answered for that platform; the characterization test PlatformProfileTests pins them.
/// </summary>
public sealed record PlatformProfile
{
    public required string Code { get; init; }

    /// <summary>The name shown to the owner (a text that names the marketplace).</summary>
    public required string DisplayName { get; init; }

    /// <summary>Offers in one batch of a Stok ve Fiyat Kontrolü round (PTT AVM: products, each with all its variants).</summary>
    public required int ReconcileBatchSize { get; init; }

    /// <summary>The shortest wait between two batches of one run.</summary>
    public required int ReconcileMinGapSeconds { get; init; }

    /// <summary>The cap of batches a run sends in one hour.</summary>
    public required int ReconcileMaxBatchesPerHour { get; init; }

    /// <summary>The default start of the daily run, Istanbul local time (staggered in the quiet hours).</summary>
    public required int ReconcileStartHour { get; init; }

    public required int ReconcileStartMinute { get; init; }

    /// <summary>
    /// Whether the marketplace's read gives stock and price per colour and size combination. False (PTT AVM): a read cannot
    /// see a combination's difference, so only whole-product full sends run and no hourly cycle is allowed.
    /// </summary>
    public required bool ReadsStockPerVariant { get; init; }

    /// <summary>
    /// Whether an invoice's marketplace delivery always carries the panel's public link (the marketplace wants a path
    /// ending in a document extension, which the provider's permanent URL has none of); false: the provider's permanent URL.
    /// </summary>
    public required bool InvoiceLinkPanelOnly { get; init; }

    /// <summary>The six marketplaces in the order the panel lists them.</summary>
    public static IReadOnlyList<PlatformProfile> All { get; } =
    [
        new()
        {
            Code = PlatformCodes.Trendyol, DisplayName = "Trendyol", ReconcileBatchSize = 500, ReconcileMinGapSeconds = 30,
            ReconcileMaxBatchesPerHour = 120, ReconcileStartHour = 1, ReconcileStartMinute = 10, ReadsStockPerVariant = true, InvoiceLinkPanelOnly = false
        },
        new()
        {
            Code = PlatformCodes.Hepsiburada, DisplayName = "Hepsiburada", ReconcileBatchSize = 500, ReconcileMinGapSeconds = 60,
            ReconcileMaxBatchesPerHour = 60, ReconcileStartHour = 1, ReconcileStartMinute = 25, ReadsStockPerVariant = true, InvoiceLinkPanelOnly = false
        },
        new()
        {
            Code = PlatformCodes.N11, DisplayName = "N11", ReconcileBatchSize = 500, ReconcileMinGapSeconds = 60,
            ReconcileMaxBatchesPerHour = 60, ReconcileStartHour = 1, ReconcileStartMinute = 40, ReadsStockPerVariant = true, InvoiceLinkPanelOnly = true
        },
        new()
        {
            Code = PlatformCodes.Pazarama, DisplayName = "Pazarama", ReconcileBatchSize = 1000, ReconcileMinGapSeconds = 60,
            ReconcileMaxBatchesPerHour = 60, ReconcileStartHour = 1, ReconcileStartMinute = 55, ReadsStockPerVariant = true, InvoiceLinkPanelOnly = true
        },
        new()
        {
            Code = PlatformCodes.PttAvm, DisplayName = "PttAVM", ReconcileBatchSize = 200, ReconcileMinGapSeconds = 120,
            ReconcileMaxBatchesPerHour = 30, ReconcileStartHour = 2, ReconcileStartMinute = 10, ReadsStockPerVariant = false, InvoiceLinkPanelOnly = true
        },
        new()
        {
            Code = PlatformCodes.Shopify, DisplayName = "Shopify", ReconcileBatchSize = 250, ReconcileMinGapSeconds = 180,
            ReconcileMaxBatchesPerHour = 20, ReconcileStartHour = 2, ReconcileStartMinute = 25, ReadsStockPerVariant = true, InvoiceLinkPanelOnly = false
        }
    ];

    private static readonly Dictionary<string, PlatformProfile> ByCode = All.ToDictionary(profile => profile.Code, StringComparer.Ordinal);
    private static readonly Dictionary<string, PlatformProfile> ByCodeIgnoreCase = All.ToDictionary(profile => profile.Code, StringComparer.OrdinalIgnoreCase);

    /// <summary>The profile of an exact stored code (Ordinal, no trimming), or null when it is not one of the six marketplaces.</summary>
    public static PlatformProfile? TryOf(string? platformCode) => platformCode is not null && ByCode.TryGetValue(platformCode, out var profile) ? profile : null;

    /// <summary>The same for a caller that always compared the code ignoring case (OrdinalIgnoreCase), still without trimming.</summary>
    public static PlatformProfile? TryOfIgnoreCase(string? platformCode) => platformCode is not null && ByCodeIgnoreCase.TryGetValue(platformCode, out var profile) ? profile : null;

    /// <summary>The profile of an exact stored code; an unknown code stops loudly instead of taking another platform's behaviour.</summary>
    public static PlatformProfile Of(string? platformCode) =>
        TryOf(platformCode) ?? throw new InvalidOperationException($"'{platformCode}' is not a marketplace platform code.");
}
