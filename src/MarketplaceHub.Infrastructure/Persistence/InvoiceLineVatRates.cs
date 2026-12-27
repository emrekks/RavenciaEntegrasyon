using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The VAT rate each order line is invoiced at (InvoiceIssuePolicy.ResolveLineVatRate): the marketplace's own rate when
// it reported one, else the product card's KDV Oranı (the line's variant found as on the order screens,
// OrderLineCatalog); null when neither is known, and the invoice is stopped ("KDV Oranı Bilinmiyor"). Never 0 by default.
// A reported rate that is not the panel's (the line's stored one, or the card's) is null too, until one of the owner's
// picks stands for it ("KDV Oranı Uyuşmuyor", InvoiceVatRateConflictPolicy).
internal static class InvoiceLineVatRates
{
    // choices: the owner's picks, from the request or kept on the invoice.
    public static async Task<InvoiceResolvedVatRates> ResolveAsync(AppDbContext db, Guid tenantId, string? platformCode, Guid connectionId, IReadOnlyCollection<OrderLine> lines, CancellationToken cancellationToken,
        IReadOnlyCollection<InvoiceVatRateChoice>? choices = null)
    {
        var rates = new Dictionary<Guid, decimal?>();
        var conflicts = new List<InvoiceVatRateConflict>();
        if (lines.Count == 0) return new(rates, conflicts);
        var catalog = await OrderLineCatalog.LoadAsync(db, tenantId, lines, _ => connectionId, cancellationToken);
        var variants = lines.ToDictionary(line => line.Id, catalog.Variant);
        var productIds = variants.Values.Where(variant => variant is not null).Select(variant => variant!.ProductId).Distinct().ToArray();
        var cardRates = productIds.Length == 0
            ? new Dictionary<Guid, decimal?>()
            : await EffectiveCatalog.Products(db).Where(product => product.TenantId == tenantId && productIds.Contains(product.Id))
                .ToDictionaryAsync(product => product.Id, product => product.VatRate, cancellationToken);
        foreach (var line in lines)
        {
            var cardRate = variants[line.Id] is { } variant ? cardRates.GetValueOrDefault(variant.ProductId) : null;
            if (InvoiceIssuePolicy.LineVatRateConflictOf(platformCode, line, cardRate) is { } conflict)
            {
                conflict = InvoiceVatRateConflictPolicy.Answer(conflict, choices);
                conflicts.Add(conflict);
                rates[line.Id] = conflict.ChosenRate;
            }
            else rates[line.Id] = InvoiceIssuePolicy.ResolveLineVatRate(platformCode, line.SourceSnapshotJson, line.VatRate, cardRate);
        }
        return new(rates, conflicts);
    }

    // The lines with the rate they are invoiced at; false when one has none (InvoiceResolvedVatRates.Refusal says why).
    public static bool TryApply(IReadOnlyList<OrderLine> lines, InvoiceResolvedVatRates rates, out IReadOnlyDictionary<Guid, decimal> resolved)
    {
        var result = new Dictionary<Guid, decimal>();
        resolved = result;
        foreach (var line in lines)
        {
            if (rates[line.Id] is not { } rate) return false;
            result[line.Id] = rate;
        }
        return true;
    }
}

// The rates of an order's lines and the lines whose rate the owner is asked (answered ones among them).
internal sealed record InvoiceResolvedVatRates(IReadOnlyDictionary<Guid, decimal?> Rates, IReadOnlyList<InvoiceVatRateConflict> Conflicts)
{
    public decimal? this[Guid orderLineId] => Rates.GetValueOrDefault(orderLineId);

    public bool AwaitsPick => Conflicts.Any(conflict => conflict.ChosenRate is null);

    // A line whose rate nobody knows comes first: no pick opens the invoice while it is there.
    public InvoiceIssueRefusal? Refusal(string? platformCode) => UnknownRefusal(platformCode) ?? (AwaitsPick ? InvoiceIssuePolicy.LineVatRateConflictFor(platformCode) : null);

    // except: lines a question of its own answers for (InvoiceSaleChoice.LinesOnlyAsked).
    public InvoiceIssueRefusal? UnknownRefusal(string? platformCode, IReadOnlySet<Guid>? except = null)
    {
        var asked = Conflicts.Select(conflict => conflict.OrderLineId).ToHashSet();
        return Rates.Any(rate => rate.Value is null && !asked.Contains(rate.Key) && except?.Contains(rate.Key) != true) ? InvoiceIssuePolicy.LineVatRateUnknownFor(platformCode) : null;
    }

    // Every pick of a request is one that stands; a pick for a rate that is not offered, or for a line nothing is asked about, does not.
    public bool Takes(IReadOnlyCollection<InvoiceVatRateChoice>? choices) => (choices ?? []).All(choice => choice is not null
        && Conflicts.Any(conflict => conflict.OrderLineId == choice.OrderLineId && conflict.ChosenRate == choice.VatRate));
}
