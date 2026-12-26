using System.Text.Json;

namespace MarketplaceHub.Application;

/// <summary>
/// A product line whose marketplace reported another VAT rate than the panel holds (owner, 26 Dec 2026: "Dursun, bana sor"):
/// StoredRate the order line's own, CardRate its product card's (null when the card holds none the panel takes). ChosenRate is
/// the owner's pick among them; null until he picks, and the invoice waits.
/// </summary>
public sealed record InvoiceVatRateConflict(Guid OrderLineId, string Description, string? Sku, decimal ReportedRate, decimal StoredRate, decimal? CardRate, decimal? ChosenRate = null);

/// <summary>The owner's pick for one line, with the rates it was made between: made between other rates than today's, it does not stand.</summary>
public sealed record InvoiceVatRateChoice(Guid OrderLineId, decimal VatRate, decimal ReportedRate, decimal StoredRate, decimal? CardRate = null);

public static class InvoiceVatRateConflictPolicy
{
    /// <summary>
    /// The conflict with the pick that stands for it: made for this line, between exactly these rates, and one of them. Anything
    /// else, two different picks among it, leaves the line unanswered. Nothing is ever picked for the owner.
    /// </summary>
    public static InvoiceVatRateConflict Answer(InvoiceVatRateConflict conflict, IReadOnlyCollection<InvoiceVatRateChoice>? choices)
    {
        var picked = (choices ?? []).Where(choice => choice is not null && choice.OrderLineId == conflict.OrderLineId
                && choice.ReportedRate == conflict.ReportedRate && choice.StoredRate == conflict.StoredRate && choice.CardRate == conflict.CardRate
                && (choice.VatRate == conflict.ReportedRate || choice.VatRate == conflict.StoredRate || choice.VatRate == conflict.CardRate))
            .Select(choice => choice.VatRate).Distinct().ToArray();
        return conflict with { ChosenRate = picked is [var rate] ? rate : null };
    }

    public static InvoiceVatRateChoice[] Choices(IEnumerable<InvoiceVatRateConflict>? conflicts) =>
        [.. (conflicts ?? []).Where(conflict => conflict.ChosenRate is not null)
            .Select(conflict => new InvoiceVatRateChoice(conflict.OrderLineId, conflict.ChosenRate!.Value, conflict.ReportedRate, conflict.StoredRate, conflict.CardRate))];

    /// <summary>The picks as the invoice keeps them (Invoice.VatRateChoicesJson); null when nothing was asked.</summary>
    public static string? Write(IEnumerable<InvoiceVatRateConflict>? conflicts) =>
        Choices(conflicts) is { Length: > 0 } choices ? JsonSerializer.Serialize(choices) : null;

    /// <summary>The picks kept on an invoice. What cannot be read counts as none: the owner is asked again.</summary>
    public static IReadOnlyCollection<InvoiceVatRateChoice> Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<InvoiceVatRateChoice[]>(json) ?? []; }
        catch (JsonException) { return []; }
    }
}
