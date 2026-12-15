using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The last check before issuing pairs the approved draft's lines with the order's lines by order line (owner 15 Dec 2026:
// new drafts list their lines in the marketplace's order, drafts stored before in id order). A mere change of position
// passes; every difference the positional check caught is still caught.
public sealed class InvoicePreIssueLineMatchTests
{
    private static readonly Guid A = new("01900000-0000-7000-8000-00000000000a");
    private static readonly Guid B = new("01900000-0000-7000-8000-00000000000b");
    private static readonly Guid C = new("01900000-0000-7000-8000-00000000000c");

    private static Invoice Invoice() => new()
    {
        InvoiceType = "EARSIVFATURA",
        SequencePurpose = "SALE",
        Currency = "TRY",
        Note = "",
        IdempotencyKey = "k",
        TaxExclusiveTotal = 125m,
        DiscountTotal = 0m,
        TaxTotal = 25m,
        PayableTotal = 150m
    };

    private static InvoiceLine Stored(Guid? orderLine, int sequence, string name, decimal quantity, decimal unitPrice, decimal vatAmount, decimal total, decimal discount = 0m) => new()
    {
        OrderLineId = orderLine,
        LineSequence = sequence,
        DescriptionSnapshot = name,
        UnitSnapshot = "ADET",
        Quantity = quantity,
        UnitPrice = unitPrice,
        DiscountAmount = discount,
        VatRate = 20m,
        VatAmount = vatAmount,
        LineTotal = total
    };

    private static InvoicePackageLineCalculation Line(Guid orderLine, string name, decimal quantity, decimal unitPrice, decimal vatAmount, decimal total, decimal discount = 0m) =>
        new(orderLine, name, null, quantity, unitPrice, discount, 20m, vatAmount, total);

    private static InvoicePackageCalculation Now(params InvoicePackageLineCalculation[] lines) => new(lines, 125m, 0m, 25m, 150m);

    // Gömlek 2 × 50 = 120 incl. VAT, Kazak 1 × 25 = 30 incl. VAT.
    private static readonly InvoicePackageLineCalculation ShirtNow = Line(A, "Gömlek", 2, 50m, 20m, 120m);
    private static readonly InvoicePackageLineCalculation SweaterNow = Line(B, "Kazak", 1, 25m, 5m, 30m);

    [Fact]
    public void ADraftStoredInIdOrder_AndOneInTheRuleOrder_BothPass()
    {
        // Stored before 15 Dec 2026: id order (A, B); the order computed now in the same order.
        var idOrder = new List<InvoiceLine> { Stored(A, 1, "Gömlek", 2, 50m, 20m, 120m), Stored(B, 2, "Kazak", 1, 25m, 5m, 30m) };
        Assert.Null(InvoicePreIssueCheck.Describe(Invoice(), idOrder, Now(ShirtNow, SweaterNow)));
        // A new draft in the marketplace's order (B first) against the same computation: the same lines, other positions.
        var ruleOrder = new List<InvoiceLine> { Stored(B, 1, "Kazak", 1, 25m, 5m, 30m), Stored(A, 2, "Gömlek", 2, 50m, 20m, 120m) };
        Assert.Null(InvoicePreIssueCheck.Describe(Invoice(), ruleOrder, Now(ShirtNow, SweaterNow)));
        Assert.Null(InvoicePreIssueCheck.Describe(Invoice(), ruleOrder, Now(SweaterNow, ShirtNow)));
    }

    [Fact]
    public void EveryRealDifferenceIsStillCaught()
    {
        var draft = new List<InvoiceLine> { Stored(B, 1, "Kazak", 1, 25m, 5m, 30m), Stored(A, 2, "Gömlek", 2, 50m, 20m, 120m) };

        Assert.Contains("adedi", InvoicePreIssueCheck.Describe(Invoice(), draft, Now(Line(A, "Gömlek", 3, 50m, 20m, 120m), SweaterNow)), StringComparison.Ordinal);
        Assert.Contains("fiyatı veya indirimi", InvoicePreIssueCheck.Describe(Invoice(), draft, Now(Line(A, "Gömlek", 2, 49m, 20m, 120m), SweaterNow)), StringComparison.Ordinal);
        Assert.Contains("fiyatı veya indirimi", InvoicePreIssueCheck.Describe(Invoice(), draft, Now(Line(A, "Gömlek", 2, 50m, 20m, 120m, discount: 1m), SweaterNow)), StringComparison.Ordinal);
        Assert.Contains("KDV", InvoicePreIssueCheck.Describe(Invoice(), draft, Now(Line(A, "Gömlek", 2, 50m, 21m, 120m), SweaterNow)), StringComparison.Ordinal);
        // A line removed or added.
        Assert.Contains("satırı sayısı", InvoicePreIssueCheck.Describe(Invoice(), draft, Now(ShirtNow)), StringComparison.Ordinal);
        Assert.Contains("satırı sayısı", InvoicePreIssueCheck.Describe(Invoice(), draft, Now(ShirtNow, SweaterNow, Line(C, "Etek", 1, 1m, 0m, 1m))), StringComparison.Ordinal);
        // The same count, another order line in place of one.
        Assert.Contains("satırları onaylananlardan farklı", InvoicePreIssueCheck.Describe(Invoice(), draft, Now(ShirtNow, Line(C, "Kazak", 1, 25m, 5m, 30m))), StringComparison.Ordinal);
        // The same amounts, swapped between the two order lines: positions alone would match, the order lines do not.
        var swapped = Now(Line(B, "Kazak", 2, 50m, 20m, 120m), Line(A, "Gömlek", 1, 25m, 5m, 30m));
        Assert.NotNull(InvoicePreIssueCheck.Describe(Invoice(), draft, swapped));
        // The totals are checked first, as before.
        Assert.Contains("Fatura tutarı", InvoicePreIssueCheck.Describe(Invoice(), draft, new InvoicePackageCalculation([ShirtNow, SweaterNow], 125m, 0m, 25m, 151m)), StringComparison.Ordinal);
    }

    [Fact]
    public void ArrangedComputedLines_KeepTheirAmounts_OnlyThePositionsMove()
    {
        var orderLines = new[]
        {
            new OrderLine { Id = A, ExternalLineId = "20", Sku = "S", TitleSnapshot = "Gömlek", RawStatus = "Created" },
            new OrderLine { Id = B, ExternalLineId = "3", Sku = "S", TitleSnapshot = "Kazak", RawStatus = "Created" }
        };
        var computed = new[] { ShirtNow, SweaterNow };
        var arranged = InvoiceLineArrangement.Computed(computed, orderLines);
        Assert.Equal([B, A], arranged.Select(line => line.OrderLineId));
        Assert.Equal(computed.OrderBy(line => line.OrderLineId), arranged.OrderBy(line => line.OrderLineId));
    }
}
