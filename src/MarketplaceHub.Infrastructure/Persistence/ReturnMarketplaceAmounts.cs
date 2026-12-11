using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;

namespace MarketplaceHub.Infrastructure.Persistence;

// A return's amounts as the marketplace wrote them for the returned line, never calculated from the order's totals.
// They are read from the line's stored marketplace snapshot (order_lines.SourceSnapshotJson: the order package line,
// or the claim's own line when the order was built from the claim), per returned unit × the returned quantity:
// - Trendyol: amount or lineGrossAmount (sale price per unit), discount or lineTotalDiscount (discount per unit), price
//   or lineUnitPrice (invoiced price per unit); the
//   per-unit discountDetails are summed when the whole line is returned. A line built from a claim carries only
//   price (getClaims orderLine), so only the invoiced amount is known there.
// - Hepsiburada: merchantUnitPrice, hbDiscount and unitPrice of the line (sale, discount, invoiced per unit; see
//   Hepsiburada), and the claim's refundAmount, kept with the claim (ReturnClaim.RefundAmount, see Line) or read from
//   the snapshot when the order was built from that claim (number = claim number).
// - n11: price (sale price per unit); for a single unit also sellerInvoiceAmount and totalSellerDiscountPrice.
// - Pazarama, PTT AVM, Shopify: no amount is stored for the returned line, so every figure stays unknown.
// A figure the marketplace did not write stays null: it is shown as unknown, never filled in from the order.
public static class ReturnMarketplaceAmounts
{
    // claimRefundAmount: the amount the marketplace reported refunding for the whole claim (ReturnClaim.RefundAmount);
    // the caller passes it only when this line is the claim's only line, so it is never counted twice.
    public static ReturnAmountsView? Line(string? platformCode, string? sourceSnapshotJson, decimal returnedQuantity, string? externalClaimId, decimal? claimRefundAmount = null, string? claimRawStatus = null)
    {
        var view = Snapshot(platformCode, sourceSnapshotJson, returnedQuantity, externalClaimId);
        // The claim as last read no longer says Refunded (the refund was taken back): the snapshot's old amount is not
        // shown; unknown stays unknown (review 2 Dec 2026).
        if (view?.RefundAmount is not null && claimRawStatus is not null
            && !string.Equals(claimRawStatus.Trim(), HepsiburadaJsonMapper.RefundedClaimStatus, StringComparison.OrdinalIgnoreCase))
            view = view with { RefundAmount = null } is { SaleAmount: null, DiscountAmount: null, InvoicedAmount: null } ? null : view with { RefundAmount = null };
        // The amount kept with the claim is its latest read (only once refunded); a snapshot of the claim is the record
        // as it was when the order was built from it, so the kept amount wins (scan 2 Dec 2026, SF-7).
        if (claimRefundAmount is not { } refund || returnedQuantity <= 0) return view;
        return (view ?? new ReturnAmountsView(null, null, null, null)) with { RefundAmount = MoneyRounding.Round(refund) };
    }

    private static ReturnAmountsView? Snapshot(string? platformCode, string? sourceSnapshotJson, decimal returnedQuantity, string? externalClaimId)
    {
        if (string.IsNullOrWhiteSpace(sourceSnapshotJson) || returnedQuantity <= 0) return null;
        try
        {
            using var document = JsonDocument.Parse(sourceSnapshotJson);
            var line = document.RootElement;
            if (line.ValueKind != JsonValueKind.Object) return null;
            var view = (platformCode ?? "").Trim().ToUpperInvariant() switch
            {
                PlatformCodes.Trendyol => Trendyol(line, returnedQuantity),
                PlatformCodes.Hepsiburada => Hepsiburada(line, returnedQuantity, externalClaimId),
                PlatformCodes.N11 => N11(line, returnedQuantity),
                _ => null
            };
            return view is { SaleAmount: null, DiscountAmount: null, InvoicedAmount: null, RefundAmount: null } ? null : view;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // A claim's (or a card's) amounts: each figure is the sum over its lines only when every line has it; one line
    // without it leaves the figure unknown, as a partial sum would read as the whole return's amount.
    public static ReturnAmountsView? Total(IReadOnlyCollection<ReturnAmountsView?> lines)
    {
        if (lines.Count == 0) return null;
        decimal? Sum(Func<ReturnAmountsView, decimal?> figure)
        {
            decimal total = 0;
            foreach (var line in lines)
            {
                if (line is null || figure(line) is not { } amount) return null;
                total += amount;
            }
            return total;
        }
        var view = new ReturnAmountsView(Sum(x => x.SaleAmount), Sum(x => x.DiscountAmount), Sum(x => x.InvoicedAmount), Sum(x => x.RefundAmount));
        return view is { SaleAmount: null, DiscountAmount: null, InvoicedAmount: null, RefundAmount: null } ? null : view;
    }

    private static ReturnAmountsView? Trendyol(JsonElement line, decimal quantity)
    {
        var price = Number(line, "price") ?? Number(line, "lineUnitPrice");
        // Trendyol's v2 names (lineGrossAmount, lineTotalDiscount, lineUnitPrice; per unit lineItemSellerDiscount +
        // lineItemTyDiscount) stand in for the old ones, which are still read first (scan 2 Dec 2026, SF-5).
        var amount = Number(line, "amount") ?? Number(line, "lineGrossAmount");
        var discount = Number(line, "discount") ?? Number(line, "lineTotalDiscount");
        if (amount is null)
            return price is { } claimPrice ? new(null, null, MoneyRounding.Round(claimPrice * quantity), null) : null;
        // The whole line returned: its units as Trendyol split them (a discount of 83.33 over three units is
        // 27.78 + 27.78 + 27.77), so the total equals Trendyol's own to the kuruş.
        if (line.TryGetProperty("discountDetails", out var details) && details.ValueKind == JsonValueKind.Array
            && details.GetArrayLength() == quantity && quantity == decimal.Truncate(quantity))
        {
            decimal unitPrices = 0, unitDiscounts = 0;
            var complete = true;
            foreach (var unit in details.EnumerateArray())
            {
                var unitDiscount = Number(unit, "lineItemDiscount")
                    ?? (Number(unit, "lineItemSellerDiscount") is { } sellerDiscount && Number(unit, "lineItemTyDiscount") is { } trendyolDiscount
                        ? sellerDiscount + trendyolDiscount
                        : null);
                if (Number(unit, "lineItemPrice") is not { } unitPrice || unitDiscount is null) { complete = false; break; }
                unitPrices += unitPrice;
                unitDiscounts += unitDiscount.Value;
            }
            if (complete) return new(MoneyRounding.Round(unitPrices + unitDiscounts), MoneyRounding.Round(unitDiscounts), MoneyRounding.Round(unitPrices), null);
        }
        return new(MoneyRounding.Round(amount.Value * quantity), discount is { } unitDiscountAmount ? MoneyRounding.Round(unitDiscountAmount * quantity) : null,
            price is { } unitPriceAmount ? MoneyRounding.Round(unitPriceAmount * quantity) : null, null);
    }

    // Hepsiburada's order line (and a claim's line) carries per unit: unitPrice (the price the customer paid, the panel's
    // invoiced price), hbDiscount.unitPrice / unitHBDiscount (Hepsiburada's own campaign discount, "Hepsiburada tarafından
    // uygulanan indirim tutarı") and merchantUnitPrice ("Merchant birim satış fiyatı", the seller's price before that
    // discount; hepsiburada-api-son.md :9425-9437, claim line :25834). Live 1 Dec 2026: merchantUnitPrice = unitPrice +
    // hbDiscount on every line carrying the three, and each refunded claim's refundAmount = unitPrice × quantity.
    // Satış = merchantUnitPrice (else unitPrice + hbDiscount), İndirim = hbDiscount, Faturalanmış = unitPrice, each × the
    // returned quantity; a figure whose field is missing, or in another currency than lira, stays unknown.
    private static ReturnAmountsView? Hepsiburada(JsonElement line, decimal quantity, string? externalClaimId)
    {
        var paid = LiraAmount(line, "unitPrice");
        var discount = LiraAmount(line, "hbDiscount", "unitPrice") ?? LiraAmount(line, "unitHBDiscount");
        var sale = LiraAmount(line, "merchantUnitPrice") ?? (paid is { } p && discount is { } d ? p + d : null);
        decimal? Times(decimal? unit) => unit is { } value ? MoneyRounding.Round(value * quantity) : null;
        return new(Times(sale), Times(discount), Times(paid), ClaimRefund(line, externalClaimId));
    }

    // The claim's refundAmount, read only when the snapshot is this claim's own record (it names this claim); an order
    // line or another claim says nothing about this refund.
    private static decimal? ClaimRefund(JsonElement line, string? externalClaimId)
    {
        var claimNumber = Text(line, "number") ?? Text(line, "claimNumber");
        if (claimNumber is null || externalClaimId is null || !string.Equals(claimNumber.Trim(), externalClaimId.Trim(), StringComparison.Ordinal)) return null;
        // The same rule as the claim read (HepsiburadaJsonMapper.ClaimRefundAmount): only a refunded claim's positive amount.
        if (!string.Equals(Text(line, "status")?.Trim(), HepsiburadaJsonMapper.RefundedClaimStatus, StringComparison.OrdinalIgnoreCase)) return null;
        if (line.TryGetProperty("refundDate", out var refundDate) && (refundDate.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(refundDate.GetString()))) return null;
        var refund = Number(line, "refundAmount");
        if (refund is null && line.TryGetProperty("refundAmount", out var refundObject) && refundObject.ValueKind == JsonValueKind.Object)
            refund = Number(refundObject, "amount");
        return refund is { } amount and > 0 ? MoneyRounding.Round(amount) : null;
    }

    // A Hepsiburada money field: {amount, currency} (currency absent or TRY) or a plain number; path walks nested objects.
    private static decimal? LiraAmount(JsonElement element, params string[] path)
    {
        var current = element;
        foreach (var name in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(name, out current)) return null;
        }
        if (current.ValueKind == JsonValueKind.Number) return current.TryGetDecimal(out var plain) ? plain : null;
        if (current.ValueKind != JsonValueKind.Object) return null;
        if (current.TryGetProperty("currency", out var currency) && currency.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(currency.GetString()) && !string.Equals(currency.GetString()!.Trim(), "TRY", StringComparison.OrdinalIgnoreCase)) return null;
        return Number(current, "amount");
    }

    private static ReturnAmountsView? N11(JsonElement line, decimal quantity)
    {
        var price = Number(line, "price");
        // sellerInvoiceAmount and totalSellerDiscountPrice are the line's; read only when one unit was ordered and returned.
        var single = quantity == 1 && Number(line, "quantity") == 1;
        return new(price is { } unit ? MoneyRounding.Round(unit * quantity) : null,
            single ? Number(line, "totalSellerDiscountPrice") is { } discount ? MoneyRounding.Round(discount) : null : null,
            single ? Number(line, "sellerInvoiceAmount") is { } invoiced ? MoneyRounding.Round(invoiced) : null : null,
            null);
    }


    private static decimal? Number(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number)) return number;
        return value.ValueKind == JsonValueKind.String && decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number
            ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText()
            : null;
}
