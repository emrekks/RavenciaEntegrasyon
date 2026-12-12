using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

public static class CapabilityEvidencePolicy
{
    public static CapabilitySupportLevel ParseSupportLevel(string? supportLevel) =>
        (supportLevel ?? string.Empty).Trim().Replace("_", string.Empty, StringComparison.Ordinal).ToUpperInvariant() switch
        {
            "SUPPORTED" => CapabilitySupportLevel.Supported,
            "NOTSUPPORTED" => CapabilitySupportLevel.NotSupported,
            "TEMPORARILYUNAVAILABLE" => CapabilitySupportLevel.TemporarilyUnavailable,
            _ => CapabilitySupportLevel.Unknown
        };

    // How long a capability verified as supported survives probes that could not tell (UNKNOWN, a rate limit, a timeout,
    // a marketplace outage): within it such a probe leaves the earlier evidence; a probe that keeps failing past it shows
    // the capability as unknown again.
    public static readonly TimeSpan InconclusiveProbeGrace = TimeSpan.FromDays(7);

    /// <summary>
    /// True when a probe that could not tell (UNKNOWN or TEMPORARILY_UNAVAILABLE) meets a capability verified as SUPPORTED
    /// within <see cref="InconclusiveProbeGrace"/>: one transient failure does not undo the evidence. A definite answer
    /// (SUPPORTED, NOT_SUPPORTED) is always written.
    /// </summary>
    public static bool KeepsEarlierSupport(PlatformCapability capability, CapabilityEvidence evidence, DateTimeOffset now) =>
        capability.SupportLevel == CapabilitySupportLevel.Supported
        && ParseSupportLevel(evidence.SupportLevel) is CapabilitySupportLevel.Unknown or CapabilitySupportLevel.TemporarilyUnavailable
        && capability.VerifiedAt is { } verified && now - verified < InconclusiveProbeGrace;

    public static void ApplyEvidence(PlatformCapability capability, CapabilityEvidence evidence)
    {
        capability.SupportLevel = ParseSupportLevel(evidence.SupportLevel);
        capability.ApiVersion = evidence.ApiVersion;
        capability.Environment = evidence.Environment;
        capability.StoreScope = evidence.StoreScope;
        capability.SourceUrl = evidence.SourceUrl;
        capability.SourceVersion = evidence.SourceVersion;
        capability.RequiredScope = evidence.RequiredScope;
        capability.ConstraintsJson = evidence.ConstraintsJson;
        capability.EvidenceNote = evidence.EvidenceNote;
        capability.FixtureChecksum = evidence.FixtureChecksum;
        capability.VerifiedAt = evidence.VerifiedAt;
        capability.BumpVersion();
    }

    public static string OfficialDocumentationHost(string platformCode) => platformCode.Trim().ToUpperInvariant() switch
    {
        PlatformCodes.Trendyol => "developers.trendyol.com",
        "TRENDYOL_EFATURAM" => "developers.trendyolefaturam.com",
        PlatformCodes.Hepsiburada => "developers.hepsiburada.com",
        PlatformCodes.Shopify => "shopify.dev",
        PlatformCodes.N11 => "developer.n11.com",
        PlatformCodes.Pazarama => "isortagim.pazarama.com",
        PlatformCodes.PttAvm => "developers.pttavm.com",
        _ => throw new ArgumentOutOfRangeException(nameof(platformCode), "Unsupported platform capability evidence scope.")
    };

    public static bool RequiresStageFixtureChecksum(string capabilityCode) => capabilityCode.Trim().ToUpperInvariant() is
        MarketplaceCapabilities.ProductWrite or MarketplaceCapabilities.InventoryWrite or MarketplaceCapabilities.PriceWrite
        or MarketplaceCapabilities.ShipmentWrite or MarketplaceCapabilities.LabelWrite or MarketplaceCapabilities.ReturnWrite
        or InvoicingCapabilities.InvoiceSubmit or InvoicingCapabilities.InvoiceCancel or InvoicingCapabilities.InvoiceDeliver;

    public static bool IsVerifiedWriteCapability(PlatformCapability? capability, PlatformConnection connection, string capabilityCode)
    {
        if (capability is null
            || capability.TenantId != connection.TenantId
            || capability.ConnectionId != connection.Id
            || !string.Equals(capability.Code, capabilityCode, StringComparison.OrdinalIgnoreCase)
            || capability.SupportLevel != CapabilitySupportLevel.Supported
            || !string.Equals(capability.ApiVersion, connection.ApiVersion, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(capability.Environment, connection.Environment, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(capability.StoreScope, connection.ExternalStoreId, StringComparison.Ordinal)
            || capability.VerifiedAt is null
            || !Uri.TryCreate(capability.SourceUrl, UriKind.Absolute, out var source)
            || source.Scheme != Uri.UriSchemeHttps
            || !source.Host.Equals(OfficialDocumentationHost(connection.PlatformCode), StringComparison.OrdinalIgnoreCase)) return false;

        if (string.Equals(connection.PlatformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase)
            || !RequiresStageFixtureChecksum(capabilityCode)
            || string.Equals(connection.PlatformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase)
                && capabilityCode.Trim().ToUpperInvariant() is MarketplaceCapabilities.PriceWrite or MarketplaceCapabilities.InventoryWrite or MarketplaceCapabilities.ShipmentWrite or MarketplaceCapabilities.ReturnWrite) return true;
        var checksum = capability.FixtureChecksum;
        return checksum is { Length: 64 } && checksum.All(Uri.IsHexDigit);
    }
}
