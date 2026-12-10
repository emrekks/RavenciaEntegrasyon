using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

/// <summary>
/// Keeps the environment boundary and the manual/automatic split in one place.
/// A STAGE connection can be exercised manually without release-evidence gates;
/// every other environment fails closed unless it is explicitly PRODUCTION.
/// The write switches (the server's FeatureFlags:ExternalWrites and the connection's own switch) are the one
/// exception to "STAGE is manual": a Hepsiburada STAGE (SIT) connection needs them like a PRODUCTION one
/// (owner decision, 10 Dec 2026: with external writes off no call goes to a marketplace, test environment or not).
/// </summary>
public static class IntegrationRuntimePolicy
{
    public static bool IsStage(PlatformConnection connection) => string.Equals(connection.Environment, "STAGE", StringComparison.OrdinalIgnoreCase);
    public static bool IsProduction(PlatformConnection connection) => string.Equals(connection.Environment, "PRODUCTION", StringComparison.OrdinalIgnoreCase);
    public static bool IsSupportedEnvironment(PlatformConnection connection) => IsStage(connection) || IsProduction(connection);
    public static bool IsActive(PlatformConnection connection) => string.Equals(connection.Status, ConnectionStatus.Active, StringComparison.OrdinalIgnoreCase);
    // A successful Stage connection test promotes DRAFT to VERIFIED. That is an
    // authenticated, operational Stage connection; Production remains stricter.
    public static bool IsOperationalStage(PlatformConnection connection) =>
        IsStage(connection)
        && string.IsNullOrWhiteSpace(connection.LastErrorCode)
        && (IsActive(connection) || string.Equals(connection.Status, ConnectionStatus.Verified, StringComparison.OrdinalIgnoreCase));
    // The one place that says which STAGE connections still send a manual write with the write switches off. Hepsiburada's
    // test (SIT) environment is not one of them (owner decision, 10 Dec 2026); Trendyol's test environment still is.
    // Every service, job and adapter gate that used to read "STAGE, or the switches on" asks this instead.
    public static bool StageSkipsWriteSwitches(PlatformConnection connection) =>
        IsStage(connection) && !string.Equals(connection.PlatformCode, "HEPSIBURADA", StringComparison.OrdinalIgnoreCase);

    public static bool IsManualStage(PlatformConnection connection, AdapterContext context) =>
        IsOperationalStage(connection) && context.Operation == IntegrationOperation.Manual;

    // Product publication, update, and archive endpoints are manually initiated
    // workflows. A successful Stage verification is therefore sufficient for
    // these writes; Production still requires ACTIVE and the existing write gate.
    public static bool IsManualProductWriteReady(PlatformConnection connection) =>
        IsActive(connection) || IsOperationalStage(connection);

    public static bool AllowsManualRead(PlatformConnection connection) =>
        IsOperationalStage(connection)
        || (IsProduction(connection)
            && (IsActive(connection) || string.Equals(connection.Status, ConnectionStatus.Verified, StringComparison.OrdinalIgnoreCase)));

    public static bool AllowsManualWrite(PlatformConnection connection, AdapterContext context, bool globalWritesEnabled, bool connectionWritesEnabled) =>
        (IsManualStage(connection, context) && (StageSkipsWriteSwitches(connection) || globalWritesEnabled && connectionWritesEnabled))
        || (IsProduction(connection) && IsActive(connection) && globalWritesEnabled && connectionWritesEnabled);

    public static bool AllowsExternalWrite(PlatformConnection connection, AdapterContext context, bool globalWritesEnabled, bool connectionWritesEnabled) =>
        context.Operation == IntegrationOperation.Automatic
            ? IsProduction(connection) && IsActive(connection) && globalWritesEnabled && connectionWritesEnabled
            : AllowsManualWrite(connection, context, globalWritesEnabled, connectionWritesEnabled);

    public static bool AllowsOneTimeHepsiburadaInvoiceDelivery(PlatformConnection connection, AdapterContext context, string? orderNumber) =>
        context.IsOneTimeInvoiceDeliveryAuthorized
        && context.Operation == IntegrationOperation.Manual
        && context.ConnectionId == connection.Id
        && string.Equals(connection.PlatformCode, "HEPSIBURADA", StringComparison.OrdinalIgnoreCase)
        && IsProduction(connection)
        && IsActive(connection)
        && !string.IsNullOrWhiteSpace(orderNumber)
        && string.Equals(context.OneTimeInvoiceDeliveryOrderNumber, orderNumber, StringComparison.Ordinal);

    public static bool AllowsAutomaticInvoiceMarketplaceDelivery(PlatformConnection connection, AdapterContext context, bool invoiceMarketplaceDeliveryWritesEnabled) =>
        invoiceMarketplaceDeliveryWritesEnabled
        && context.IsAutomaticInvoiceMarketplaceDelivery
        && context.Operation == IntegrationOperation.Automatic
        && context.ConnectionId == connection.Id
        && IsProduction(connection)
        && IsActive(connection)
        && (string.Equals(connection.PlatformCode, "TRENDYOL", StringComparison.OrdinalIgnoreCase)
            || string.Equals(connection.PlatformCode, "HEPSIBURADA", StringComparison.OrdinalIgnoreCase)
            || string.Equals(connection.PlatformCode, "SHOPIFY", StringComparison.OrdinalIgnoreCase));

    public static bool AllowsAutomaticInvoiceMarketplaceDeliveryQueue(bool globalWritesEnabled, bool invoiceMarketplaceDeliveryWritesEnabled) =>
        globalWritesEnabled && invoiceMarketplaceDeliveryWritesEnabled;

    public static bool AllowsExplicitManualInvoiceMarketplaceDelivery(
        PlatformConnection connection,
        AdapterContext context,
        bool globalWritesEnabled,
        bool connectionWritesEnabled) =>
        context.IsExplicitManualInvoiceDelivery
        && context.Operation == IntegrationOperation.Manual
        && context.ConnectionId == connection.Id
        && (string.Equals(connection.PlatformCode, "TRENDYOL", StringComparison.OrdinalIgnoreCase)
            || string.Equals(connection.PlatformCode, "HEPSIBURADA", StringComparison.OrdinalIgnoreCase)
            || string.Equals(connection.PlatformCode, "SHOPIFY", StringComparison.OrdinalIgnoreCase))
        && AllowsExternalWrite(connection, context, globalWritesEnabled, connectionWritesEnabled);

    public static bool RequiresSensitiveConfirmation(PlatformConnection connection) => !IsStage(connection);

    public static bool TryResolveBaseAddress(string environment, Uri stageBaseAddress, Uri productionBaseAddress, out Uri baseAddress)
    {
        baseAddress = default!;
        if (!stageBaseAddress.IsAbsoluteUri || !productionBaseAddress.IsAbsoluteUri
            || stageBaseAddress.Scheme != Uri.UriSchemeHttps || productionBaseAddress.Scheme != Uri.UriSchemeHttps
            || Uri.Compare(stageBaseAddress, productionBaseAddress, UriComponents.HttpRequestUrl, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0)
            return false;
        if (string.Equals(environment, "STAGE", StringComparison.OrdinalIgnoreCase)) { baseAddress = stageBaseAddress; return true; }
        if (string.Equals(environment, "PRODUCTION", StringComparison.OrdinalIgnoreCase)) { baseAddress = productionBaseAddress; return true; }
        return false;
    }
}

public static class ManualInvoiceDeliveryPolicy
{
    public static bool RequiresReadOnlyInspection(string? previousStatus) =>
        previousStatus is "STARTED" or "UNKNOWN" or "MANUAL_REVIEW";

    public static bool CanSubmitAfterPrecheck(string? previousStatus, MarketplaceInvoiceStatus currentMarketplaceStatus) =>
        !RequiresReadOnlyInspection(previousStatus)
        && currentMarketplaceStatus == MarketplaceInvoiceStatus.NotInvoiced;

    // Report item 11: an owner-uploaded document goes to every marketplace with an invoice link service, under that
    // marketplace's rules (n11: an https link to a pdf, png or jpeg and the 16-character number; Pazarama and PTT AVM:
    // an https link to a document, as their automatic delivery sends it).
    public static bool SupportsManualDocument(string? platformCode) =>
        platformCode is "TRENDYOL" or "HEPSIBURADA" or "SHOPIFY" or "N11" or "PAZARAMA" or "PTTAVM";

    // n11, Pazarama and PTT AVM cannot read an invoice back before the write (UNVERIFIED): the owner's local state (an
    // observed invoice, a hand-set "uploaded") decides, as in the automatic delivery.
    public static bool ReadsUnverified(string? platformCode) => platformCode is "N11" or "PAZARAMA" or "PTTAVM";

    public static bool RequiresDocumentExtension(string? platformCode) => ReadsUnverified(platformCode);

    public static bool HasDocumentExtension(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && new[] { ".pdf", ".png", ".jpeg", ".jpg" }.Any(extension => uri.AbsolutePath.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
}

public enum IntegrationOperation { Manual, Automatic }
