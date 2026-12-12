using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// How the invoice job processor reads answers and builds its keys and marketplace lookups: pure functions, no I/O.
internal static class InvoiceJobReadRules
{
    internal static string? PazaramaOrderId(string? customerSnapshotJson)
    {
        if (string.IsNullOrWhiteSpace(customerSnapshotJson)) return null;
        try
        {
            using var document = JsonDocument.Parse(customerSnapshotJson);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("pazaramaOrderId", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
        }
        catch (JsonException) { return null; }
    }

    internal static string NormalizeRemoteStatus(string? value) => string.IsNullOrWhiteSpace(value)
        ? "EMPTY"
        : value.Trim().Replace('-', '_').Replace(' ', '_').ToUpperInvariant();

    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static Guid? ReadPackageId(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.TryGetProperty("packageId", out var value)
                && value.ValueKind == JsonValueKind.String
                && Guid.TryParse(value.GetString(), out var packageId) ? packageId : null;
        }
        catch (JsonException) { return null; }
    }

    // The order's date, last change and storefront and the package's last status time, for the marketplace read.
    internal static PackageLookup? LookupFor(DateTimeOffset? orderedAt, DateTimeOffset? lastModifiedAt, string? storeFrontCode, ShipmentPackage? package) =>
        orderedAt is null ? null : new PackageLookup(package?.StatusOccurredAt, new OrderLookupHint(orderedAt, lastModifiedAt, storeFrontCode), InvoiceOnly: true);

    internal static ExternalInvoiceDeliveryReference WithLookup(ExternalInvoiceDeliveryReference reference, Order? order, ShipmentPackage? package) =>
        reference with { Lookup = LookupFor(order?.OrderedAt, order?.LastRemoteModifiedAt, order?.StoreFrontCode, package) };

    internal static string? ShopifyOrderGid(string? externalOrderId)
    {
        if (string.IsNullOrWhiteSpace(externalOrderId)) return null;
        if (externalOrderId.StartsWith("gid://shopify/Order/", StringComparison.Ordinal)) return externalOrderId;
        return long.TryParse(externalOrderId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _)
            ? $"gid://shopify/Order/{externalOrderId}"
            : null;
    }

    internal static bool HasExactDeliveryProof(InvoiceDeliveryStatus status, string? invoiceNumber, string? invoiceLink) =>
        InvoiceDeliveryProofPolicy.HasExactProof(status, invoiceNumber, invoiceLink);

    internal static bool HasExactDeliveryProof(InvoiceDeliveryStatus status, string? invoiceNumber, IReadOnlyCollection<string> ownInvoiceLinks) =>
        InvoiceDeliveryProofPolicy.HasExactProof(status, invoiceNumber, ownInvoiceLinks);

    // The delivery's "micro" mark (Trendyol then requires a GİB-format number): a micro export by the one rule
    // (MicroExportRule), or an order whose kind is unknown; an order no longer found keeps the domestic form, as before.
    internal static bool NeedsMicroExportInvoiceFields(string? platformCode, string? storeFrontCode, string? customerSnapshotJson) =>
        InvoiceIssuePolicy.NeedsMicroExportInvoiceFields(MicroExportRule.Classify(platformCode, storeFrontCode, customerSnapshotJson));
}
