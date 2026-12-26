using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// Whether the job or effect a request key holds was made for this very request (B23): a key answers its repeat only then, any other
// request under it is refused. Each compares what its row keeps for good, since the row outlives the API's own 24-hour record, and
// what the person asked for, never what the server worked out of it: a store skipped, a line the marketplace had closed or a size
// added to the model since must neither refuse an honest repeat nor let a wider request pass as done.
internal static class RequestKeyMatches
{
    internal static bool ShipmentAction(string heldPayloadJson, Guid packageId, string action, string commandPayload) =>
        JsonSerializer.Deserialize<ShipmentActionJobPayload>(heldPayloadJson) is { } held && held.PackageId == packageId && held.Action == action && held.PayloadJson == commandPayload;

    internal static bool CommonLabel(string heldPayloadJson, Guid packageId, int boxQuantity, decimal volumetricHeight, string format) =>
        JsonSerializer.Deserialize<CommonLabelJobPayload>(heldPayloadJson) is { } held && held.PackageId == packageId && held.BoxQuantity == boxQuantity
        && held.VolumetricHeight == decimal.Round(volumetricHeight, 2, MidpointRounding.ToEven) && string.Equals(held.Format, format, StringComparison.OrdinalIgnoreCase);

    internal static bool LabelProbe(string heldPayloadJson, Guid packageId, string capability, int boxQuantity, decimal volumetricHeight) =>
        JsonSerializer.Deserialize<CapabilityProbeJobPayload>(heldPayloadJson) is { } held && held.PackageId == packageId && held.CapabilityCode == capability
        && held.BoxQuantity == boxQuantity && held.VolumetricHeight == decimal.Round(volumetricHeight, 2, MidpointRounding.ToEven);

    // The product cards as they were sent. A job queued before they were kept (22 Dec 2026) is compared by its variants; one without
    // those answers as it did.
    internal static bool StockResend(string heldPayloadJson, StockResendRequest request, IReadOnlyCollection<Guid> variantIds)
    {
        try
        {
            if (JsonSerializer.Deserialize<PriceInventoryJobPayload>(heldPayloadJson) is not { ResendVariantIds: { } resent } held) return true;
            return held.ResendRideAlong == request.AcknowledgeRideAlong
                && (held.ResendProductIds is { } asked ? asked.ToHashSet().SetEquals(request.ProductIds ?? []) : variantIds.ToHashSet().SetEquals(resent));
        }
        catch (JsonException) { return true; }
    }

    // The carrier a change names; null when the payload is no JSON object that names one.
    internal static string? CargoProviderOf(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("cargoProvider", out var provider) && provider.ValueKind == JsonValueKind.String
                ? provider.GetString()!.Trim() : null;
        }
        catch (JsonException) { return null; }
    }

    private const string AskedPrefix = "asked:";

    // What an effect or a run keeps of the request it was made for: a digest of the choices, blanks and order left out.
    private static string Asked(params object?[] choices) => AskedPrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(choices))));
    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static string Number(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    // A Hepsiburada package: its lines and everything else chosen in the window (carrier, desi, parcels, address, barcode).
    internal static string PackageOf(OrderPackageCreateRequest request) => Asked(
        request.LineItems.OrderBy(line => line.OrderLineId).Select(line => $"{line.OrderLineId:N}:{Number(line.Quantity)}").ToArray(),
        Text(request.Barcode), Text(request.CargoCompany), Text(request.Carrier), Text(request.CreationReason), request.Deci, request.ParcelQuantity, Text(request.ShippingAddressLabel), Text(request.ShippingModel));

    // An effect from before 22 Dec 2026 keeps no request and answers as it did.
    internal static bool Package(string? heldValue, OrderPackageCreateRequest request) => heldValue?.StartsWith(AskedPrefix, StringComparison.Ordinal) != true || heldValue == PackageOf(request);

    // A return decision as it was asked: no lines named is another choice than some named, and files and return shipment count too.
    internal static string ReturnDecisionOf(ReturnDecisionCommand command) => Asked(
        command.Action.Trim().ToUpperInvariant(), Text(command.ReasonCode), Text(command.Explanation), Text(command.FinalizedWith), command.AddToStock,
        command.ReturnLineIds?.Distinct().Order().ToArray(), command.StockLineIds?.Distinct().Order().ToArray(),
        command.StockLines?.OrderBy(line => line.ReturnLineId).Select(line => $"{line.ReturnLineId:N}:{Number(line.Quantity)}").ToArray(),
        (command.EvidenceAssetIds ?? []).Distinct().Order().ToArray(),
        Text(command.ReturnShipment?.ShipmentCompanyId), Text(command.ReturnShipment?.TrackingNumber), Text(command.ReturnShipment?.DeliveryReceiptNumber));

    // The runs of one start of the full stock and price check keep, behind the start's key, the stores and the way it asked for: a
    // store that was skipped then has no run to tell it by.
    internal static string ReconcileStart(string requestKey, IEnumerable<Guid> connectionIds, string mode) => $"{requestKey}:{Asked(connectionIds.Distinct().Order().ToArray(), mode)[AskedPrefix.Length..][..32]}";
}
