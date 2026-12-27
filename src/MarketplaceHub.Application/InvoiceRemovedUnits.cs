using System.Text.Json;

namespace MarketplaceHub.Application;

/// <summary>
/// The returned or cancelled units of one line of a partly returned or cancelled order not invoiced yet (owner, 27 Dec 2026:
/// "default bu olsun ama bize kesmeden önce sorsun ürün dahil edilsin mi"). Left out unless he includes them. CanInclude: some
/// choice holding them has an exact amount (InvoiceRemovedUnitsPolicy); Reason says in one sentence why not.
/// </summary>
/// <param name="Kind">RETURNED or CANCELLED.</param>
public sealed record InvoiceRemovedUnits(Guid OrderLineId, string Kind, string Description, string? Sku, decimal OrderedQuantity, decimal CancelledQuantity, decimal ReturnedQuantity,
    bool Included = false, bool CanInclude = false, string? Reason = null);

/// <summary>"Dahil Et" for one line's returned or cancelled units, with the units it was chosen on: once those are others, it does not stand.</summary>
public sealed record InvoiceRemovedUnitChoice(Guid OrderLineId, string Kind, decimal OrderedQuantity, decimal CancelledQuantity, decimal ReturnedQuantity);

public static class InvoiceRemovedUnitChoicePolicy
{
    public const string Returned = "RETURNED";
    public const string Cancelled = "CANCELLED";

    public const string DiscountReason = "Sipariş indiriminin bu ürüne düşen payı bilinmiyor; dahil edilirse tutar doğrulanamaz.";
    public const string UnknownDiscountReason = "Bu ürünün indirimsiz satıldığı pazaryeri verisinden doğrulanamıyor; dahil edilirse tutar yanlış olabilir.";
    public const string TotalsReason = "Pazaryerinin sipariş tutarı ürün fiyatlarıyla eşleşmiyor; dahil edilirse tutar doğrulanamaz.";

    /// <summary>The choice has no exact amount, but another one has: the invoice waits for it.</summary>
    public const string OtherChoiceNeeded = "Bu seçimle fatura tutarı doğrulanamıyor; sipariş indiriminin hangi ürüne ait olduğu bilinmiyor. Fatura, tutarı doğrulanan bir seçim yapana kadar bekler.";
    public const string IncludeAllNeeded = "Bu seçimle fatura tutarı doğrulanamıyor; sipariş indiriminin hangi ürüne ait olduğu bilinmiyor. Çıkarılan ürünlerin hepsini dahil edersen fatura sipariş tutarıyla kesilir.";

    /// <summary>The included product's VAT rate is not known (InvoiceIssuePolicy.LineVatRateUnknown): leaving it out opens the invoice again.</summary>
    public const string IncludedVatRateUnknown = "Dahil ettiğin ürünün KDV oranı bilinmiyor; bu ürünle fatura kesilmez. Çıkar’ı seç ya da ürün kartına KDV oranını girip önizlemeyi yeniden aç.";

    /// <summary>Kept on the invoice, but the line's units are others now: the issue stops and he is asked again.</summary>
    public const string ChangedDetail = "Faturaya dahil etmeyi seçtiğin ürünün iade ya da iptal adedi değişti.";

    public static bool Stands(InvoiceRemovedUnitChoice? choice, InvoiceRemovedUnits asked) => choice is not null && choice.OrderLineId == asked.OrderLineId && choice.Kind == asked.Kind
        && choice.OrderedQuantity == asked.OrderedQuantity && choice.CancelledQuantity == asked.CancelledQuantity && choice.ReturnedQuantity == asked.ReturnedQuantity;

    /// <summary>Every choice was made for units asked about now and can be included: a request holding any other is refused, never half taken.</summary>
    public static bool Takes(IReadOnlyCollection<InvoiceRemovedUnitChoice>? choices, IReadOnlyCollection<InvoiceRemovedUnits> asked) =>
        (choices ?? []).All(choice => asked.Any(units => units.Included && Stands(choice, units)));

    public static InvoiceRemovedUnitChoice[] Choices(IEnumerable<InvoiceRemovedUnits>? asked) => [.. (asked ?? []).Where(units => units.Included)
        .Select(units => new InvoiceRemovedUnitChoice(units.OrderLineId, units.Kind, units.OrderedQuantity, units.CancelledQuantity, units.ReturnedQuantity))];

    /// <summary>The included units as the invoice keeps them (Invoice.RemovedUnitChoicesJson); null when none is included.</summary>
    public static string? Write(IEnumerable<InvoiceRemovedUnits>? asked) => Choices(asked) is { Length: > 0 } choices ? JsonSerializer.Serialize(choices) : null;

    /// <summary>The choices kept on an invoice; null when they cannot be read, which stands for no order: the owner is asked again.</summary>
    public static IReadOnlyCollection<InvoiceRemovedUnitChoice>? Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<InvoiceRemovedUnitChoice[]>(json); }
        catch (JsonException) { return null; }
    }
}
