using MarketplaceHub.Domain;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class InvoiceAmountsTests
{
    [Fact]
    public void ResolvesOrderTotalsUsingPackageAggregatesWhenEveryActivePackageHasTotals()
    {
        var packages = new[]
        {
            new InvoicePackageTotalSource(100m, 120m, 20m),
            new InvoicePackageTotalSource(200m, 240m, 40m)
        };

        var totals = InvoiceAmounts.ResolveOrderTotals(999m, 888m, 77m, packages);

        Assert.Equal(new InvoiceOrderTotals(360m, 60m, 300m), totals);
    }

    [Fact]
    public void ResolvesOrderTotalsFromOrderWhenPackagePayableDataIsIncomplete()
    {
        var packages = new[]
        {
            new InvoicePackageTotalSource(100m, 120m, 20m),
            new InvoicePackageTotalSource(0m, 240m, 40m)
        };

        var totals = InvoiceAmounts.ResolveOrderTotals(300m, 360m, 60m, packages);

        Assert.Equal(new InvoiceOrderTotals(360m, 60m, 300m), totals);
    }

    [Fact]
    public void AllocatesDiscountAndVatAcrossPackageLinesWithoutChangingPayableTotal()
    {
        var sources = new[]
        {
            new InvoicePackageLineSource(Guid.NewGuid(), "Ürün A", "A", 1m, 110m, 10m),
            new InvoicePackageLineSource(Guid.NewGuid(), "Ürün B", "B", 1m, 120m, 20m)
        };

        Assert.True(InvoiceAmounts.TryCalculatePackage(sources, 230m, 23m, 207m, out var result, out var error));
        Assert.Null(error);
        Assert.NotNull(result);
        Assert.Equal(180m, result.TaxExclusiveTotal);
        Assert.Equal(20m, result.DiscountTotal);
        Assert.Equal(27m, result.TaxTotal);
        Assert.Equal(207m, result.PayableTotal);
        Assert.Equal(new[] { 99m, 108m }, result.Lines.Select(line => line.PayableAmount));
    }

    // A 0 TL gift is a line of its own at 0 TL: neither the discount's remainder nor the rounding kuruş lands on it, wherever it stands.
    [Theory]
    [InlineData(90)]
    [InlineData(90.01)]
    public void AGiftLineStaysAtZeroWhateverTheDiscountAndTheRounding(decimal payable)
    {
        var sources = new[]
        {
            new InvoicePackageLineSource(Guid.NewGuid(), "Ürün A", "A", 1m, 33.33m, 20m),
            new InvoicePackageLineSource(Guid.NewGuid(), "Ürün B", "B", 1m, 33.33m, 20m),
            new InvoicePackageLineSource(Guid.NewGuid(), "Ürün C", "C", 1m, 33.34m, 20m),
            new InvoicePackageLineSource(Guid.NewGuid(), "Hediye", "G", 1m, 0m, 20m)
        };

        Assert.True(InvoiceAmounts.TryCalculatePackage(sources, 100m, 10m, payable, out var result, out var error), error);
        Assert.Equal((0m, 0m, 0m, 0m), (result!.Lines[3].UnitPrice, result.Lines[3].DiscountAmount, result.Lines[3].VatAmount, result.Lines[3].PayableAmount));
        Assert.Equal(payable, result.Lines.Sum(line => line.PayableAmount));
        Assert.Equal(result.PayableTotal, result.TaxExclusiveTotal + result.TaxTotal);
    }

    // A discount of a few kuruş over many equal lines: the rounded shares pass it (or fall short), and no line may take less than 0 or
    // more than its own amount.
    [Theory]
    [InlineData(6, 10, 0.03)]
    [InlineData(30, 10, 0.15)]
    [InlineData(40, 0.01, 0.10)]
    [InlineData(5, 0.02, 0.06)]
    [InlineData(9, 0.03, 0.13)]
    public void ASmallDiscountOverManyEqualLinesIsSharedOut(int count, decimal price, decimal discount)
    {
        var sources = Enumerable.Range(0, count).Select(index => Line(1m, price, 20m, $"Ürün {index}")).ToArray();
        var payable = count * price - discount;

        Assert.True(InvoiceAmounts.TryCalculatePackage(sources, count * price, discount, payable, out var result, out var error), error);
        Assert.All(result!.Lines, line => Assert.InRange(line.PayableAmount, 0m, price));
        Assert.Equal(payable, result.Lines.Sum(line => line.PayableAmount));
        Assert.Equal(payable, result.PayableTotal);
        Assert.Equal(result.PayableTotal, result.TaxExclusiveTotal + result.TaxTotal);
    }

    [Fact]
    public void PutsTheRoundingKurusOnALineThatCarriesVat()
    {
        var sources = new[]
        {
            new InvoicePackageLineSource(Guid.NewGuid(), "KDV'li", "A", 1m, 100m, 20m),
            new InvoicePackageLineSource(Guid.NewGuid(), "KDV'siz", "B", 1m, 50m, 0m)
        };

        Assert.True(InvoiceAmounts.TryCalculatePackage(sources, 150.01m, 0m, 150.01m, out var result, out var error));
        Assert.Null(error);
        Assert.NotNull(result);
        Assert.Equal(0m, result.Lines[1].VatAmount);
        Assert.Equal(50m, result.Lines[1].PayableAmount);
        Assert.Equal(100.01m, result.Lines[0].PayableAmount);
        Assert.Equal(16.68m, result.Lines[0].VatAmount);
        Assert.Equal(150.01m, result.Lines.Sum(line => line.PayableAmount));
        Assert.Equal(result.PayableTotal, result.TaxExclusiveTotal + result.TaxTotal);
    }

    [Fact]
    public void PutsTheRoundingKurusOnTheNetWhenNoLineCarriesVat()
    {
        var sources = new[]
        {
            new InvoicePackageLineSource(Guid.NewGuid(), "A", "A", 1m, 100m, 0m),
            new InvoicePackageLineSource(Guid.NewGuid(), "B", "B", 2m, 25m, 0m)
        };

        Assert.True(InvoiceAmounts.TryCalculatePackage(sources, 149.99m, 0m, 149.99m, out var result, out var error));
        Assert.Null(error);
        Assert.NotNull(result);
        Assert.All(result.Lines, line => Assert.Equal(0m, line.VatAmount));
        Assert.Equal(49.99m, result.Lines[1].PayableAmount);
        Assert.Equal(24.995m, result.Lines[1].UnitPrice);
        Assert.Equal(0m, result.TaxTotal);
        Assert.Equal(149.99m, result.TaxExclusiveTotal);
    }

    [Theory]
    [InlineData(200, 23, 207)]
    [InlineData(230, 40, 207)]
    [InlineData(230, 23, 220)]
    public void RejectsPackageTotalsThatDoNotReconcile(decimal gross, decimal discount, decimal payable)
    {
        var sources = new[] { new InvoicePackageLineSource(Guid.NewGuid(), "Ürün", "SKU", 1m, 230m, 10m) };

        Assert.False(InvoiceAmounts.TryCalculatePackage(sources, gross, discount, payable, out var result, out var error));
        Assert.Null(result);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void SelectsEInvoiceOnlyForCommercialCustomerWithAvailableEInvoiceAddress()
    {
        Assert.Equal("TEMELFATURA", InvoiceAmounts.TrendyolInvoiceType("{\"commercial\":true}", "{\"invoiceAddress\":{\"eInvoiceAvailable\":true}}"));
        Assert.Equal("EARSIVFATURA", InvoiceAmounts.TrendyolInvoiceType("{\"commercial\":false}", "{\"invoiceAddress\":{\"eInvoiceAvailable\":true}}"));
        Assert.Equal("EARSIVFATURA", InvoiceAmounts.TrendyolInvoiceType("{\"commercial\":true}", "{}"));
    }

    [Fact]
    public void Reads_e_invoice_availability_from_the_flat_trendyol_invoice_address_snapshot()
    {
        // TrendyolJsonMapper stores the invoiceAddress object itself as the snapshot root.
        const string flat = "{\"company\":\"Örnek A.Ş.\",\"taxNumber\":\"1234567890\",\"eInvoiceAvailable\":true}";

        Assert.Equal("TEMELFATURA", InvoiceAmounts.TrendyolInvoiceType("{\"commercial\":true}", flat));
        Assert.Equal("EARSIVFATURA", InvoiceAmounts.TrendyolInvoiceType("{\"commercial\":true}", "{\"eInvoiceAvailable\":false}"));
        Assert.Equal("EARSIVFATURA", InvoiceAmounts.TrendyolInvoiceType("{\"commercial\":false}", flat));
    }

    [Fact]
    public void Flat_e_invoice_flag_wins_over_a_nested_one()
    {
        Assert.Equal("EARSIVFATURA", InvoiceAmounts.TrendyolInvoiceType("{\"commercial\":true}", "{\"eInvoiceAvailable\":false,\"invoiceAddress\":{\"eInvoiceAvailable\":true}}"));
        Assert.Equal("EARSIVFATURA", InvoiceAmounts.TrendyolInvoiceType("[]", "[]"));
    }

    // --- Order totals ---------------------------------------------------------------------------------------------

    [Fact]
    public void ResolvesOrderTotalsFromTheOrderWhenItHasNoActivePackage()
    {
        var totals = InvoiceAmounts.ResolveOrderTotals(300m, 360m, 60m, []);

        Assert.Equal(new InvoiceOrderTotals(360m, 60m, 300m), totals);
    }

    // Gross and discount come from the packages together or from the order together: one package without a gross amount
    // leaves both to the order, while the payable amounts of the packages are still complete and are used.
    [Fact]
    public void ResolvesGrossAndDiscountFromTheOrderWhenOnePackageHasNoGrossAmount()
    {
        var packages = new[]
        {
            new InvoicePackageTotalSource(100m, 120m, 20m),
            new InvoicePackageTotalSource(200m, 0m, 40m)
        };

        var totals = InvoiceAmounts.ResolveOrderTotals(999m, 888m, 77m, packages);

        Assert.Equal(new InvoiceOrderTotals(888m, 77m, 300m), totals);
    }

    // --- Package calculation: what is refused, and in which words ---------------------------------------------------

    private static InvoicePackageLineSource Line(decimal quantity, decimal unitPrice, decimal vatRate, string name = "Ürün") =>
        new(Guid.NewGuid(), name, name, quantity, unitPrice, vatRate);

    private static void AssertRefused(IReadOnlyList<InvoicePackageLineSource> lines, decimal gross, decimal discount, decimal payable, string expectedError)
    {
        Assert.False(InvoiceAmounts.TryCalculatePackage(lines, gross, discount, payable, out var result, out var error));
        Assert.Null(result);
        Assert.Equal(expectedError, error);
    }

    [Fact]
    public void APackageWithoutLinesOrWithoutAPayableAmountIsRefused()
    {
        const string message = "Paket tutarı veya faturalanabilir ürün kalemi bulunamadı.";
        AssertRefused([], 100m, 0m, 100m, message);
        AssertRefused([Line(1m, 100m, 20m)], 100m, 100m, 0m, message);
        AssertRefused([Line(1m, 100m, 20m)], 100m, 0m, -1m, message);
    }

    [Theory]
    [InlineData(0, 100, 20)]
    [InlineData(-1, 100, 20)]
    [InlineData(1, -0.01, 20)]
    [InlineData(1, 100, -1)]
    public void OneLineWithAnInvalidQuantityPriceOrVatRateRefusesThePackage(decimal quantity, decimal unitPrice, decimal vatRate) =>
        AssertRefused([Line(1m, 100m, 20m), Line(quantity, unitPrice, vatRate)], 0m, 0m, 100m, "Ürün miktarı, fiyatı veya KDV oranı geçersiz.");

    // The lines, the gross amount, the discount and the payable amount must agree to the kuruş (one kuruş of rounding apart);
    // the refusal says that the amounts disagree, whichever of them is off.
    [Theory]
    [InlineData(200, 10, 190)] // the lines add up to 230, the package says 200
    [InlineData(230, 23, 220)] // 230 − 23 is not 220
    [InlineData(230, 23, 206.98)] // two kuruş off
    public void TotalsThatDisagreeAreRefusedAsDisagreeingTotals(decimal gross, decimal discount, decimal payable)
    {
        Assert.False(InvoiceAmounts.TryCalculatePackage([Line(1m, 230m, 10m)], gross, discount, payable, out var result, out var error));
        Assert.Null(result);
        Assert.Contains("birbiriyle uyuşmuyor", error, StringComparison.Ordinal);
    }

    // Each amount may be one kuruş off on its own; when the two differences add up to two kuruş the invoice total would not
    // be the package total any more, and the package is refused.
    [Fact]
    public void TwoKurusOfRoundingBetweenLinesAndPackageIsRefused() =>
        AssertRefused([Line(1m, 100m, 20m), Line(1m, 50m, 0m)], 150.01m, 10m, 140.02m, "Yuvarlama sonrası fatura toplamı paket toplamıyla uyuşmuyor.");

    // The last line that has a price takes whatever the rounded shares leave; what it cannot carry goes to the line before it.
    // Each of the first four one-kuruş lines takes a whole kuruş (0.6 rounds up): the last line would get −0.01.
    [Fact]
    public void ADiscountRemainderTheLastLineCannotCarryGoesToTheLineBeforeIt() =>
        Assert.Equal(new[] { 0m, 0m, 0m, 0.01m, 0.01m }, Calculated([Line(1m, 0.01m, 20m), Line(1m, 0.01m, 20m), Line(1m, 0.01m, 20m), Line(1m, 0.01m, 20m), Line(1m, 0.01m, 20m)],
            0m, 0.03m, 0.02m).Lines.Select(line => line.PayableAmount));

    // A free line after them takes no part of the discount, so it no longer refuses the package.
    [Fact]
    public void ADiscountRemainderNeverFallsOnAFreeLastLine()
    {
        Assert.Equal(new[] { 0m, 0.01m, 0m }, Calculated([Line(1m, 0.01m, 20m), Line(1m, 0.01m, 20m), Line(1m, 0m, 20m)], 0m, 0.01m, 0.01m).Lines.Select(line => line.PayableAmount));
        Assert.Equal(new[] { 0.04m, 0.04m, 0.03m, 0m }, Calculated([Line(1m, 0.04m, 20m), Line(1m, 0.04m, 20m), Line(1m, 0.04m, 20m), Line(1m, 0m, 20m)], 0m, 0.01m, 0.11m).Lines.Select(line => line.PayableAmount));
    }

    // --- Package calculation: the amounts ---------------------------------------------------------------------------

    private static InvoicePackageCalculation Calculated(IReadOnlyList<InvoicePackageLineSource> lines, decimal gross, decimal discount, decimal payable)
    {
        Assert.True(InvoiceAmounts.TryCalculatePackage(lines, gross, discount, payable, out var result, out var error), error);
        Assert.Null(error);
        Assert.NotNull(result);
        // What every invoice must hold: the lines add up to the package's payable amount, and net + VAT is the total.
        Assert.Equal(result.PayableTotal, result.Lines.Sum(line => line.PayableAmount));
        Assert.Equal(result.PayableTotal, result.TaxExclusiveTotal + result.TaxTotal);
        Assert.Equal(result.TaxTotal, result.Lines.Sum(line => line.VatAmount));
        return result;
    }

    [Fact]
    public void ALineKeepsItsIdentityAndItsUnitPriceIsTheNetPriceOfOneUnit()
    {
        var source = new InvoicePackageLineSource(Guid.NewGuid(), "Gömlek", "GML-1", 2m, 60m, 20m);

        var line = Assert.Single(Calculated([source], 120m, 0m, 120m).Lines);

        Assert.Equal(new InvoicePackageLineCalculation(source.OrderLineId, "Gömlek", "GML-1", 2m, 50m, 0m, 20m, 20m, 120m), line);
    }

    // A marketplace that reports neither a gross amount nor a discount: the gross is the lines' own total and the discount
    // is what is missing to the payable amount.
    [Fact]
    public void WithoutPackageGrossAndDiscountTheLinesTotalAndTheDifferenceToThePayableAmountAreUsed()
    {
        var result = Calculated([Line(1m, 110m, 10m), Line(1m, 120m, 20m)], 0m, 0m, 207m);

        Assert.Equal(180m, result.TaxExclusiveTotal);
        Assert.Equal(20m, result.DiscountTotal);
        Assert.Equal(27m, result.TaxTotal);
        Assert.Equal(207m, result.PayableTotal);
        Assert.Equal(new[] { 99m, 108m }, result.Lines.Select(line => line.PayableAmount));
    }

    // 1.00 over three equal lines is 0.33 + 0.33 and the remainder, 0.34, on the last line: the discount is shared in full,
    // so no rounding kuruş is left to move into a line's VAT.
    [Fact]
    public void TheLastLineTakesTheRemainderOfTheDiscount()
    {
        var result = Calculated([Line(1m, 10m, 20m), Line(1m, 10m, 20m), Line(1m, 10m, 20m)], 30m, 1m, 29m);

        Assert.Equal(new[] { 9.67m, 9.67m, 9.66m }, result.Lines.Select(line => line.PayableAmount));
        Assert.Equal(new[] { 1.61m, 1.61m, 1.61m }, result.Lines.Select(line => line.VatAmount));
        Assert.Equal(new[] { 0.27m, 0.27m, 0.28m }, result.Lines.Select(line => line.DiscountAmount));
        Assert.Equal(0.82m, result.DiscountTotal);
        Assert.Equal(24.17m, result.TaxExclusiveTotal);
        Assert.Equal(4.83m, result.TaxTotal);
    }

    // The calculation accepts a gift line (price 0): it takes no discount and no VAT, and may be the last line. The draft
    // validation accepts it too (Confirm_OfAFreeLineAtAVatRateIsQueuedWithTheLineAtZero).
    [Fact]
    public void TheCalculationKeepsAFreeLineAtZero()
    {
        var result = Calculated([Line(1m, 100m, 20m), Line(1m, 0m, 20m, "Hediye")], 100m, 10m, 90m);

        Assert.Equal(new[] { 90m, 0m }, result.Lines.Select(line => line.PayableAmount));
        Assert.Equal(new[] { 15m, 0m }, result.Lines.Select(line => line.VatAmount));
        Assert.Equal(new[] { 75m, 0m }, result.Lines.Select(line => line.UnitPrice));
        Assert.Equal(8.33m, result.DiscountTotal);
    }

    // One kuruş between the package's amounts is rounding: the invoice is still cut, at the package's payable amount, and
    // the kuruş goes to the VAT of the line that carries VAT.
    [Fact]
    public void OneKurusBetweenThePackageAmountsIsToleratedAndGoesToTheVatLine()
    {
        var result = Calculated([Line(1m, 100m, 20m), Line(1m, 50m, 0m)], 150m, 10m, 140.01m);

        Assert.Equal(140.01m, result.PayableTotal);
        Assert.Equal(new[] { 93.34m, 46.67m }, result.Lines.Select(line => line.PayableAmount));
        Assert.Equal(new[] { 15.56m, 0m }, result.Lines.Select(line => line.VatAmount));
    }

    // A kuruş too many is taken from the last VAT line whose VAT can give it, down to a VAT of exactly zero.
    [Fact]
    public void AKurusTooManyIsTakenFromTheLastLineWhoseVatCoversIt()
    {
        // 0.06 at 20%: 0.05 net + 0.01 VAT. The package pays 100.05 for lines of 100.06.
        var result = Calculated([Line(1m, 100m, 20m), Line(1m, 0.06m, 20m)], 100.05m, 0m, 100.05m);

        Assert.Equal(new[] { 100m, 0.05m }, result.Lines.Select(line => line.PayableAmount));
        Assert.Equal(new[] { 16.67m, 0m }, result.Lines.Select(line => line.VatAmount));
    }

    // A line's VAT never goes below zero: a line whose VAT is already 0 is passed over for the one before it.
    [Fact]
    public void AKurusTooManyIsNeverTakenFromALineWithoutVatAmount()
    {
        // 0.02 at 20% rounds to 0.02 net and no VAT. The package pays 100.01 for lines of 100.02.
        var result = Calculated([Line(1m, 100m, 20m), Line(1m, 0.02m, 20m)], 100.01m, 0m, 100.01m);

        Assert.Equal(new[] { 99.99m, 0.02m }, result.Lines.Select(line => line.PayableAmount));
        Assert.Equal(new[] { 16.66m, 0m }, result.Lines.Select(line => line.VatAmount));
    }

    // Without any VAT the kuruş comes off the net of the last line that can give it, down to a line of exactly zero, and
    // never off a line that is already free.
    [Fact]
    public void WithoutVatAKurusTooManyComesOffTheLastLineThatCanGiveIt()
    {
        var toZero = Calculated([Line(1m, 100m, 0m), Line(1m, 0.01m, 0m)], 100m, 0m, 100m);
        Assert.Equal(new[] { 100m, 0m }, toZero.Lines.Select(line => line.PayableAmount));
        Assert.Equal(new[] { 100m, 0m }, toZero.Lines.Select(line => line.UnitPrice));

        var pastTheFreeLine = Calculated([Line(1m, 100m, 0m), Line(1m, 0m, 0m, "Hediye")], 99.99m, 0m, 99.99m);
        Assert.Equal(new[] { 99.99m, 0m }, pastTheFreeLine.Lines.Select(line => line.PayableAmount));
        Assert.Equal(new[] { 99.99m, 0m }, pastTheFreeLine.Lines.Select(line => line.UnitPrice));
    }

    // --- VAT split ----------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(120, 20, 100, 20, 120)]
    [InlineData(110, 10, 100, 10, 110)]
    [InlineData(100, 0, 100, 0, 100)]
    [InlineData(0, 20, 0, 0, 0)]
    [InlineData(100.005, 20, 83.34, 16.67, 100.01)] // the payable amount is rounded to the kuruş first, half a kuruş up
    [InlineData(0.02, 20, 0.02, 0, 0.02)]
    public void AVatIncludedAmountSplitsIntoNetAndVat(decimal payable, decimal vatRate, decimal expectedNet, decimal expectedVat, decimal expectedPayable) =>
        Assert.Equal(new VatIncludedInvoiceAmount(expectedNet, expectedVat, expectedPayable), InvoiceAmounts.FromVatIncluded(payable, vatRate));

    [Fact]
    public void ANegativeAmountOrVatRateIsNeverSplit()
    {
        Assert.Equal("payableAmount", Assert.Throws<ArgumentOutOfRangeException>(() => InvoiceAmounts.FromVatIncluded(-0.01m, 20m)).ParamName);
        Assert.Equal("vatRate", Assert.Throws<ArgumentOutOfRangeException>(() => InvoiceAmounts.FromVatIncluded(100m, -1m)).ParamName);
    }

    // --- The amount in words (the invoice note) -----------------------------------------------------------------------

    [Theory]
    [InlineData("0", "YALNIZ: SIFIR TÜRK LİRASI")]
    [InlineData("0.05", "YALNIZ: SIFIR TÜRK LİRASI BEŞ KURUŞ")]
    [InlineData("1", "YALNIZ: BİR TÜRK LİRASI")]
    [InlineData("10", "YALNIZ: ON TÜRK LİRASI")]
    [InlineData("11", "YALNIZ: ON BİR TÜRK LİRASI")]
    [InlineData("35", "YALNIZ: OTUZ BEŞ TÜRK LİRASI")]
    [InlineData("49", "YALNIZ: KIRK DOKUZ TÜRK LİRASI")]
    [InlineData("60", "YALNIZ: ALTMIŞ TÜRK LİRASI")]
    [InlineData("70", "YALNIZ: YETMİŞ TÜRK LİRASI")]
    [InlineData("90", "YALNIZ: DOKSAN TÜRK LİRASI")]
    [InlineData("100", "YALNIZ: YÜZ TÜRK LİRASI")]
    [InlineData("101", "YALNIZ: YÜZ BİR TÜRK LİRASI")]
    [InlineData("120.50", "YALNIZ: YÜZ YİRMİ TÜRK LİRASI ELLİ KURUŞ")]
    [InlineData("258", "YALNIZ: İKİ YÜZ ELLİ SEKİZ TÜRK LİRASI")]
    [InlineData("1000", "YALNIZ: BİN TÜRK LİRASI")]
    [InlineData("1001", "YALNIZ: BİN BİR TÜRK LİRASI")]
    [InlineData("2000", "YALNIZ: İKİ BİN TÜRK LİRASI")]
    [InlineData("11000", "YALNIZ: ON BİR BİN TÜRK LİRASI")]
    [InlineData("21345.67", "YALNIZ: YİRMİ BİR BİN ÜÇ YÜZ KIRK BEŞ TÜRK LİRASI ALTMIŞ YEDİ KURUŞ")]
    [InlineData("101000", "YALNIZ: YÜZ BİR BİN TÜRK LİRASI")]
    [InlineData("1000000", "YALNIZ: BİR MİLYON TÜRK LİRASI")]
    [InlineData("1001000", "YALNIZ: BİR MİLYON BİN TÜRK LİRASI")]
    [InlineData("2000001", "YALNIZ: İKİ MİLYON BİR TÜRK LİRASI")]
    [InlineData("123456789", "YALNIZ: YÜZ YİRMİ ÜÇ MİLYON DÖRT YÜZ ELLİ ALTI BİN YEDİ YÜZ SEKSEN DOKUZ TÜRK LİRASI")]
    [InlineData("987654321.99", "YALNIZ: DOKUZ YÜZ SEKSEN YEDİ MİLYON ALTI YÜZ ELLİ DÖRT BİN ÜÇ YÜZ YİRMİ BİR TÜRK LİRASI DOKSAN DOKUZ KURUŞ")]
    [InlineData("1000000000", "YALNIZ: BİR MİLYAR TÜRK LİRASI")]
    [InlineData("1234567890123", "YALNIZ: BİR TRİLYON İKİ YÜZ OTUZ DÖRT MİLYAR BEŞ YÜZ ALTMIŞ YEDİ MİLYON SEKİZ YÜZ DOKSAN BİN YÜZ YİRMİ ÜÇ TÜRK LİRASI")]
    [InlineData("9.995", "YALNIZ: ON TÜRK LİRASI")] // rounded to the kuruş first
    [InlineData("0.994", "YALNIZ: SIFIR TÜRK LİRASI DOKSAN DOKUZ KURUŞ")]
    public void TheInvoiceNoteSpellsTheAmountInTurkish(string amount, string expected) =>
        Assert.Equal(expected, InvoiceAmounts.TurkishInvoiceNote(decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void ANegativeAmountHasNoInvoiceNote() =>
        Assert.Equal("amount", Assert.Throws<ArgumentOutOfRangeException>(() => InvoiceAmounts.TurkishInvoiceNote(-0.01m)).ParamName);

    // --- Document type and the corporate buyer ------------------------------------------------------------------------

    // Outside Trendyol only an explicit e-Invoice flag of the marketplace selects the e-Invoice, under any of its names
    // and on either snapshot; a flag that says no, another field that happens to be true or a snapshot that is no object
    // keep the e-Archive.
    [Theory]
    [InlineData("{\"eInvoiceAvailable\":true}", "{}", "TEMELFATURA")]
    [InlineData("{\"isEInvoice\":true}", "{}", "TEMELFATURA")]
    [InlineData("{\"isEInvoiceObliged\":true}", "{}", "TEMELFATURA")]
    [InlineData("{\"ISEINVOICEOBLIGED\":true}", "{}", "TEMELFATURA")]
    [InlineData("{}", "{\"isEInvoiceObliged\":true}", "TEMELFATURA")]
    [InlineData("{\"isEInvoice\":false}", "{\"isEInvoice\":true}", "TEMELFATURA")]
    [InlineData("{\"isEInvoice\":true}", "{\"isEInvoice\":false}", "TEMELFATURA")]
    [InlineData("{\"isEInvoice\":false}", "{}", "EARSIVFATURA")]
    [InlineData("{\"isEInvoice\":\"true\"}", "{}", "EARSIVFATURA")]
    [InlineData("{\"commercial\":true}", "{\"corporate\":true}", "EARSIVFATURA")]
    [InlineData("[]", "[true]", "EARSIVFATURA")]
    [InlineData("", " ", "EARSIVFATURA")]
    public void OutsideTrendyolOnlyAnExplicitEInvoiceFlagSelectsTheEInvoice(string customer, string invoiceAddress, string expected) =>
        Assert.Equal(expected, InvoiceAmounts.InvoiceDocumentType("PAZARAMA", customer, invoiceAddress));

    // Trendyol needs both of its own statements (a commercial buyer and an e-Invoice address), however its code is written.
    [Theory]
    [InlineData("TRENDYOL")]
    [InlineData(" trendyol ")]
    public void TrendyolNeedsTheCommercialBuyerNextToTheEInvoiceFlag(string platformCode)
    {
        Assert.Equal("EARSIVFATURA", InvoiceAmounts.InvoiceDocumentType(platformCode, "{\"commercial\":false}", "{\"eInvoiceAvailable\":true}"));
        Assert.Equal("TEMELFATURA", InvoiceAmounts.InvoiceDocumentType(platformCode, "{\"commercial\":true}", "{\"eInvoiceAvailable\":true}"));
    }

    [Theory]
    [InlineData("{\"commercial\":true}", "not json")]
    [InlineData("not json", "{\"eInvoiceAvailable\":true}")]
    [InlineData("{\"commercial\":true}", "[]")]
    [InlineData("{\"commercial\":true}", "{\"invoiceAddress\":{\"eInvoiceAvailable\":false}}")]
    [InlineData("{\"commercial\":true}", "{\"invoiceAddress\":\"Reşitpaşa Mah.\"}")]
    [InlineData("{\"commercial\":\"true\"}", "{\"eInvoiceAvailable\":true}")]
    public void ATrendyolSnapshotThatDoesNotSayEInvoiceKeepsTheEArchive(string customer, string invoiceAddress) =>
        Assert.Equal("EARSIVFATURA", InvoiceAmounts.TrendyolInvoiceType(customer, invoiceAddress));

    // Every name a marketplace gives the tax number, the identity number and the company name is read.
    [Theory]
    [InlineData("{\"taxId\":\"1234567890\"}")]
    [InlineData("{\"vkn\":\"1234567890\"}")]
    [InlineData("{\"vkn\":1234567890}")]
    [InlineData("{\"customerTaxNumber\":\"1234567890\"}")]
    [InlineData("{\"invoiceTaxNumber\":\"1234567890\"}")]
    [InlineData("{\"taxIdentityNumber\":\"1234567890\"}")]
    [InlineData("{\"taxIdentifier\":\" 1234567890 \"}")]
    [InlineData("{\"companyName\":\"Ali Veli Ticaret\",\"identityNumber\":\"10000000146\"}")]
    [InlineData("{\"companyName\":\"Ali Veli Ticaret\",\"tcIdentityNumber\":\"10000000146\"}")]
    [InlineData("{\"companyName\":\"Ali Veli Ticaret\",\"turkishIdentityNumber\":\"10000000146\"}")]
    [InlineData("{\"companyName\":\"Ali Veli Ticaret\",\"customerIdentityNumber\":\"10000000146\"}")]
    [InlineData("{\"companyName\":\"Ali Veli Ticaret\",\"nationalIdentityNumber\":\"10000000146\"}")]
    [InlineData("{\"companyName\":\"Ali Veli Ticaret\",\"tcId\":\"10000000146\"}")]
    [InlineData("{\"companyName\":\"Ali Veli Ticaret\",\"tckn\":\"10000000146\"}")]
    [InlineData("{\"companyTitle\":\"Ali Veli Ticaret\",\"identityNo\":\"10000000146\"}")]
    [InlineData("{\"company\":\"Ali Veli Ticaret\",\"identityNo\":\"10000000146\"}")]
    [InlineData("{\"tradeName\":\"Ali Veli Ticaret\",\"identityNo\":\"10000000146\"}")]
    [InlineData("{\"legalName\":\"Ali Veli Ticaret\",\"identityNo\":\"10000000146\"}")]
    [InlineData("{\"businessName\":\"Ali Veli Ticaret\",\"identityNo\":\"10000000146\"}")]
    // Found up to three levels below the snapshot root, a list counting as a level.
    [InlineData("{\"a\":{\"b\":{\"c\":{\"taxNumber\":\"1234567890\"}}}}")]
    [InlineData("{\"parties\":[{\"name\":\"Kargo\"},{\"taxNumber\":\"1234567890\"}]}")]
    public void ACorporateBuyerIsRecognisedUnderEveryFieldName(string invoiceAddress)
    {
        Assert.True(InvoiceAmounts.IsCorporateBuyer("{}", invoiceAddress));
        Assert.True(InvoiceAmounts.IsCorporateBuyer(invoiceAddress, ""));
    }

    [Theory]
    // Deeper than three levels is not searched.
    [InlineData("{\"a\":{\"b\":{\"c\":{\"d\":{\"taxNumber\":\"1234567890\"}}}}}")]
    // Lists inside lists count their levels too.
    [InlineData("[[[[{\"taxNumber\":\"1234567890\"}]]]]")]
    // A list without a corporate entry.
    [InlineData("{\"parties\":[{\"name\":\"Kargo\"},{\"name\":\"Alıcı\"}]}")]
    // Letters among the digits are no tax or identity number, even next to a company name.
    [InlineData("{\"companyName\":\"Ali Veli Ticaret\",\"taxNumber\":\"12345abcde\"}")]
    [InlineData("{\"companyName\":\"Ali Veli Ticaret\",\"identityNo\":\"1234567\"}")]
    public void WithoutACorporateFieldTheBuyerIsNotCorporate(string invoiceAddress) =>
        Assert.False(InvoiceAmounts.IsCorporateBuyer("{}", invoiceAddress));
}
