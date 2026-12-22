using System.Text.Json.Nodes;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

internal static class HepsiburadaStaleOrderEnrichmentPolicy
{
    private static readonly IReadOnlySet<string> RefreshableRemoteFacts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "marketplaceInvoiceStatus",
        "invoiceStatus",
        "marketplaceCargoProviderName",
        "cargoProviderName"
    };

    public static int Apply(Order order, IReadOnlyCollection<OrderLine> lines, RemoteOrder remote, DateTimeOffset observedAt)
    {
        if (!string.Equals(order.ExternalOrderId, remote.ExternalOrderId, StringComparison.Ordinal)
            || remote.LastModifiedAt >= order.LastRemoteModifiedAt)
            return 0;

        var orderChanged = false;
        var lineUpdates = 0;

        if (order.ShipmentDueAt is null && remote.ShipmentDueAt is { } dueAt)
        {
            order.ShipmentDueAt = dueAt;
            orderChanged = true;
        }

        var customer = MergeSnapshot(order.CustomerSnapshotJson, remote.CustomerSnapshotJson, RefreshableRemoteFacts);
        if (customer.Changed)
        {
            OrderSnapshots.Write(order, customer: customer.Json!);
            orderChanged = true;
        }

        var shipmentAddress = MergeSnapshot(order.ShipmentAddressSnapshotJson, remote.ShipmentAddressSnapshotJson);
        if (shipmentAddress.Changed)
        {
            OrderSnapshots.Write(order, shipmentAddress: shipmentAddress.Json!);
            orderChanged = true;
        }

        var invoiceAddress = MergeSnapshot(order.InvoiceAddressSnapshotJson, remote.InvoiceAddressSnapshotJson);
        if (invoiceAddress.Changed)
        {
            OrderSnapshots.Write(order, invoiceAddress: invoiceAddress.Json!);
            orderChanged = true;
        }

        foreach (var remoteLine in remote.Lines)
        {
            var line = HepsiburadaOrderLineMatcher.FindExistingLine(remoteLine, lines, remote.Lines);
            if (line is null) continue;
            var changed = false;

            if (!string.Equals(line.ExternalLineId, remoteLine.ExternalLineId, StringComparison.Ordinal))
            {
                line.ExternalLineId = remoteLine.ExternalLineId;
                changed = true;
            }

            if (string.IsNullOrWhiteSpace(line.Barcode) && !string.IsNullOrWhiteSpace(remoteLine.Barcode))
            {
                line.Barcode = remoteLine.Barcode;
                changed = true;
            }

            if (IsFallbackTitle(line.TitleSnapshot, line.Sku)
                && !string.IsNullOrWhiteSpace(remoteLine.Title)
                && !string.Equals(remoteLine.Title.Trim(), remoteLine.Sku.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                line.TitleSnapshot = remoteLine.Title;
                changed = true;
            }

            var lineSnapshot = MergeSnapshot(line.SourceSnapshotJson, remoteLine.SourceSnapshotJson);
            if (lineSnapshot.Changed)
            {
                // The rate an older read is the first to report (a line built from a return claim has none and is stored with 0) is the
                // line's rate too: the invoice gate reads "reported" from this JSON and the rate from the line.
                if (InvoiceIssuePolicy.IsLineVatRateUnknown(PlatformCodes.Hepsiburada, line.SourceSnapshotJson)
                    && InvoiceIssuePolicy.ReportedLineVatRate(PlatformCodes.Hepsiburada, lineSnapshot.Json) is { } reportedVatRate)
                    line.VatRate = reportedVatRate;
                line.SourceSnapshotJson = lineSnapshot.Json;
                changed = true;
            }

            if (!changed) continue;
            line.BumpVersion();
            lineUpdates++;
        }

        if (!orderChanged && lineUpdates == 0) return 0;

        order.UpdatedAt = observedAt;
        order.BumpVersion();
        return 1 + lineUpdates;
    }

    private static bool IsFallbackTitle(string title, string sku) =>
        string.IsNullOrWhiteSpace(title)
        || string.Equals(title.Trim(), sku.Trim(), StringComparison.OrdinalIgnoreCase);

    private static (string? Json, bool Changed) MergeSnapshot(string? existingJson, string? remoteJson, IReadOnlySet<string>? refreshableFacts = null)
    {
        var target = ParseObject(existingJson);
        var remote = ParseObject(remoteJson);
        if (remote.Count == 0) return (existingJson, false);

        var original = target.ToJsonString();
        MergeMissing(target, remote, refreshableFacts ?? EmptyFactSet);
        var merged = target.ToJsonString();
        return string.Equals(original, merged, StringComparison.Ordinal)
            ? (existingJson, false)
            : (merged, true);
    }

    private static readonly IReadOnlySet<string> EmptyFactSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    private static JsonObject ParseObject(string? json)
    {
        try
        {
            if (JsonNode.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json) is JsonObject value) return value;
        }
        catch (System.Text.Json.JsonException) { }

        return new JsonObject();
    }

    private static void MergeMissing(JsonObject target, JsonObject remote, IReadOnlySet<string> refreshableFacts)
    {
        foreach (var (remoteKey, remoteValue) in remote.ToList())
        {
            if (IsEmpty(remoteValue)) continue;
            var targetKey = target.Select(property => property.Key)
                .FirstOrDefault(key => string.Equals(key, remoteKey, StringComparison.OrdinalIgnoreCase));
            if (targetKey is null)
            {
                target[remoteKey] = remoteValue?.DeepClone();
                continue;
            }

            var targetValue = target[targetKey];
            // The read is older than what the order holds: it only fills a fact the order does not
            // know yet ("UNKNOWN" is not knowledge); it never rolls a known invoice status or carrier back.
            if (refreshableFacts.Contains(remoteKey))
            {
                if (IsEmpty(targetValue) || targetValue is JsonValue placeholder && placeholder.TryGetValue<string>(out var known) && string.Equals(known.Trim(), "UNKNOWN", StringComparison.OrdinalIgnoreCase))
                    target[targetKey] = remoteValue?.DeepClone();
                continue;
            }

            if (IsEmpty(targetValue))
                target[targetKey] = remoteValue?.DeepClone();
            else if (targetValue is JsonObject targetObject && remoteValue is JsonObject remoteObject)
                MergeMissing(targetObject, remoteObject, refreshableFacts);
        }
    }

    private static bool IsEmpty(JsonNode? value) => value is null
        || value is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var text) && string.IsNullOrWhiteSpace(text)
        || value is JsonObject jsonObject && jsonObject.Count == 0
        || value is JsonArray jsonArray && jsonArray.Count == 0;
}
