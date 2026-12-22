using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// Whether the job or effect a request key holds was made for this very request (B23): a key answers its repeat only then, any other
// request under it is refused. Each compares what its row keeps for good, since the row outlives the API's own 24-hour record.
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

    // A resend job queued without its selection (before the selection was kept) answers as it did.
    internal static bool StockResend(string heldPayloadJson, IReadOnlyCollection<Guid> variantIds, bool rideAlong)
    {
        try
        {
            return JsonSerializer.Deserialize<PriceInventoryJobPayload>(heldPayloadJson) is not { ResendVariantIds: { } resent } held || held.ResendRideAlong == rideAlong && variantIds.ToHashSet().SetEquals(resent);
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

    private const string PackageLinesPrefix = "lines:";

    // The lines a Hepsiburada package was asked for, as its effect keeps them; an effect from before 22 Dec 2026 keeps none and
    // answers as it did.
    internal static string PackageLinesOf(IReadOnlyList<PackageCreateLineRequest> lines) => PackageLinesPrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Join('|', lines.OrderBy(line => line.OrderLineId).Select(line => string.Create(CultureInfo.InvariantCulture, $"{line.OrderLineId:N}:{line.Quantity:0.####}"))))));

    internal static bool PackageLines(string? heldValue, IReadOnlyList<PackageCreateLineRequest> lines) =>
        heldValue?.StartsWith(PackageLinesPrefix, StringComparison.Ordinal) != true || heldValue == PackageLinesOf(lines);
}
