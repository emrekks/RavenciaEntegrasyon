using System.Text.Json;

namespace MarketplaceHub.Application;

/// <summary>
/// A product line whose marketplace reported another VAT rate than the panel holds (owner, 26 Dec 2026: "Dursun, bana sor"):
/// StoredRate the order line's own, CardRate its product card's (null when the card holds none the panel takes). ChosenRate is
/// the owner's pick among them; null until he picks, and the invoice waits.
/// </summary>
public sealed record InvoiceVatRateConflict(Guid OrderLineId, string Description, string? Sku, decimal ReportedRate, decimal StoredRate, decimal? CardRate, decimal? ChosenRate = null)
{
    /// <summary>The rates he may pick, in the order they are shown; the screen shows these and the server takes no other.</summary>
    public IReadOnlyList<decimal> OfferedRates => InvoiceVatRateConflictPolicy.Offered(ReportedRate, StoredRate, CardRate);
}

/// <summary>The owner's pick for one line, with the rates it was made between: made between other rates than today's, it does not stand.</summary>
public sealed record InvoiceVatRateChoice(Guid OrderLineId, decimal VatRate, decimal ReportedRate, decimal StoredRate, decimal? CardRate = null);

public static class InvoiceVatRateConflictPolicy
{
    /// <summary>
    /// The reported rate, the card's and the one stored on the line, each once. A stored 0 that neither the marketplace nor the card
    /// says is no rate but what a read without one left behind (a return claim, T-2): an unknown VAT is never 0%, so it is not
    /// offered. It still makes a conflict, and the only rate left is still asked, never taken for him.
    /// </summary>
    public static IReadOnlyList<decimal> Offered(decimal reported, decimal stored, decimal? card)
    {
        List<decimal> rates = [reported];
        if (card is { } cardRate) rates.Add(cardRate);
        if (stored != 0m) rates.Add(stored);
        return [.. rates.Distinct()];
    }

    /// <summary>
    /// The conflict with the pick that stands for it: made for this line, between exactly these rates, and one of them. Anything
    /// else, two different picks among it, leaves the line unanswered. Nothing is ever picked for the owner.
    /// </summary>
    public static InvoiceVatRateConflict Answer(InvoiceVatRateConflict conflict, IReadOnlyCollection<InvoiceVatRateChoice>? choices)
    {
        var picked = (choices ?? []).Where(choice => choice is not null && choice.OrderLineId == conflict.OrderLineId
                && choice.ReportedRate == conflict.ReportedRate && choice.StoredRate == conflict.StoredRate && choice.CardRate == conflict.CardRate
                && conflict.OfferedRates.Contains(choice.VatRate))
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
