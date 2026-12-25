using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class ReportParcelDesiTests
{
    private static readonly Guid Sweater = Guid.CreateVersion7();
    private static readonly Guid Coat = Guid.CreateVersion7();
    private static readonly Guid Knitwear = Guid.CreateVersion7();

    [Fact]
    public void AUnitDesiIsTheMeanOfTheBilledDesiSpreadOverTheUnits_ZeroBandsIncluded()
    {
        // Seven single sweaters billed as 0 desi, three as 1: about 0.3 a unit, not the median's 0.
        var parcels = Enumerable.Repeat(Parcel(0m, (Sweater, Knitwear, 1m)), 7)
            .Concat(Enumerable.Repeat(Parcel(1m, (Sweater, Knitwear, 1m)), 3))
            // Two coats in one parcel of 4 desi: 2 a unit.
            .Concat(Enumerable.Repeat(Parcel(4m, (Coat, Knitwear, 2m)), 3));

        var learned = ReportParcelDesi.Learn(parcels);

        Assert.Equal(0.3m, learned.ByProduct[Sweater]);
        Assert.Equal(2m, learned.ByProduct[Coat]);
        Assert.Equal(13, learned.Parcels);
        Assert.Equal(Math.Round((0m * 7 + 1m * 3 + 2m * 3) / 13, 2), learned.ByCategory[Knitwear]);
        Assert.NotNull(learned.Overall);
    }

    [Fact]
    public void AProductWithTooFewParcelsTakesItsCategory_AndTooFewInAllLearnsNoStoreMean()
    {
        var other = Guid.CreateVersion7();
        var learned = ReportParcelDesi.Learn(
            Enumerable.Repeat(Parcel(1m, (Sweater, Knitwear, 1m)), 5).Append(Parcel(2m, (other, Knitwear, 1m))));

        Assert.False(learned.ByProduct.ContainsKey(other));
        Assert.Equal(learned.ByCategory[Knitwear], learned.For(other, Knitwear));
        Assert.Null(learned.Overall);
        Assert.Null(ReportParcelDesi.Learned.None.For(Sweater, Knitwear));
    }

    // Hepsiburada billed every order it had put above 2 desi at the 0 to 2 desi price: once every product of the order has
    // been measured the measured desi wins over the declared one (L22-2).
    [Fact]
    public void AMeasuredDesiWinsOverTheOneHepsiburadaDeclared_OnlyWhenEveryLineIsMeasured()
    {
        var learned = ReportParcelDesi.Learn(Enumerable.Repeat(Parcel(1m, (Sweater, null, 1m)), 3));
        Assert.Equal((1m, ReportParcelDesi.Measured), ReportParcelDesi.ForOrder(3m, [(3m, Sweater, null, 1m)], learned));
        Assert.Equal((2m, ReportParcelDesi.Measured), ReportParcelDesi.ForOrder(6m, [(3m, Sweater, null, 2m)], learned));
        Assert.Equal((6m, ReportParcelDesi.Marketplace), ReportParcelDesi.ForOrder(6m, [(3m, Sweater, null, 1m), (3m, Coat, null, 1m)], learned));
        Assert.Equal((3m, ReportParcelDesi.Marketplace), ReportParcelDesi.ForOrder(3m, [(3m, Sweater, null, 1m)], ReportParcelDesi.Learned.None));
    }

    // B09: five parcels of 4 desi hold one sweater; the coat on the same orders was cancelled in full and never shipped.
    [Fact]
    public void ALineCancelledInFullLearnsNothingFromTheParcel_ForItsProductOrItsCategory()
    {
        var outerwear = Guid.CreateVersion7();
        var learned = ReportParcelDesi.Learn(Enumerable.Repeat(Parcel(4m, (Sweater, Knitwear, 1m), (Coat, outerwear, 0m)), 5));

        Assert.Equal((4m, 4m, 5), (learned.ByProduct[Sweater], learned.ByCategory[Knitwear], learned.Parcels));
        Assert.False(learned.ByProduct.ContainsKey(Coat));
        Assert.False(learned.ByCategory.ContainsKey(outerwear));
        Assert.Equal(((decimal?)null, ReportParcelDesi.Default), ReportParcelDesi.ForOrder(null, [(null, Coat, outerwear, 1m)], learned));
        // Cancelled in part: the units that shipped share the parcel; parcels billed as 0 desi still count.
        var part = ReportParcelDesi.Learn(Enumerable.Repeat(Parcel(4m, (Sweater, null, 1m), (Coat, null, 1m)), 3).Concat(Enumerable.Repeat(Parcel(0m, (Coat, null, 1m), (Sweater, null, 0m)), 3)));
        Assert.Equal((2m, 1m), (part.ByProduct[Sweater], part.ByProduct[Coat]));
    }

    // B09's twin: the desi Hepsiburada declared is the parcel's of an order whose products are not all measured, so a line cancelled in full counts there no more
    // than in Learn, whether it carries a desi or not.
    [Fact]
    public void TheDeclaredDesiLeavesOutALineCancelledInFull()
    {
        const string two = """{"totalDeci":2}""", five = """{"totalDeci":5}""", none = """{"sku":"x"}""";
        Assert.Equal(7m, ReportParcelDesi.Declared([(two, 1m), (five, 1m)]));
        Assert.Equal(2m, ReportParcelDesi.Declared([(two, 1m), (five, 0m)]));
        Assert.Equal(2m, ReportParcelDesi.Declared([(two, 1m), (none, 0m)]));
        Assert.Null(ReportParcelDesi.Declared([(two, 1m), (none, 1m)]));
        Assert.Null(ReportParcelDesi.Declared([(two, 0m), (five, 0m)]));
    }

    [Fact]
    public void TheOrdersDesiComesFromTheMarketplaceForAnUnmeasuredProduct_ThenTheEnteredDesi_ThenTheMeasuredOne()
    {
        var learned = ReportParcelDesi.Learn(Enumerable.Repeat(Parcel(1m, (Sweater, Knitwear, 2m)), 10));

        Assert.Equal((2.2m, ReportParcelDesi.Marketplace), ReportParcelDesi.ForOrder(2.2m, [(1.5m, Coat, null, 2m)], learned));
        Assert.Equal((3m, ReportParcelDesi.Manual), ReportParcelDesi.ForOrder(null, [(1.5m, Sweater, Knitwear, 2m)], learned));
        // Two sweaters measured at 0.5 a unit make one parcel of 1 desi, not 1 + 1.
        Assert.Equal((1m, ReportParcelDesi.Measured), ReportParcelDesi.ForOrder(null, [(null, Sweater, Knitwear, 2m)], learned));
        Assert.Equal((2m, ReportParcelDesi.Measured), ReportParcelDesi.ForOrder(null, [(1.5m, Coat, null, 1m), (null, Sweater, Knitwear, 1m)], learned));
    }

    [Fact]
    public void AnOrderWithNothingKnownKeepsTheOneDesiParcel_AndAStoreMeanCountsAsTheDefault()
    {
        Assert.Equal(((decimal?)null, ReportParcelDesi.Default), ReportParcelDesi.ForOrder(null, [(null, Sweater, null, 2m)], ReportParcelDesi.Learned.None));
        // Only the entered line is known: the other counts as one desi, as before.
        Assert.Equal((3m, ReportParcelDesi.Default), ReportParcelDesi.ForOrder(null, [(2m, Coat, null, 1m), (null, Sweater, null, 1m)], ReportParcelDesi.Learned.None));

        var learned = ReportParcelDesi.Learn(Enumerable.Repeat(Parcel(1m, (Sweater, null, 2m)), 10));
        Assert.Equal((2m, ReportParcelDesi.Default), ReportParcelDesi.ForOrder(null, [(null, Coat, null, 3m)], learned));
    }

    [Fact]
    public void ALearnedParcelTakesTheNearestWholeDesi_ADeclaredOrEnteredOneIsKeptForTheTariff()
    {
        // 0.35 a unit: like the billed parcels, two units go as 1 desi, three as 1, four as 1.4 → 1, five as 1.75 → 2.
        var learned = ReportParcelDesi.Learn(Enumerable.Repeat(Parcel(0m, (Sweater, null, 1m)), 13).Concat(Enumerable.Repeat(Parcel(1m, (Sweater, null, 1m)), 7)));
        Assert.Equal(0.35m, learned.ByProduct[Sweater]);
        Assert.Equal(1m, ReportParcelDesi.ForOrder(null, [(null, Sweater, null, 2m)], learned).Desi);
        Assert.Equal(1m, ReportParcelDesi.ForOrder(null, [(null, Sweater, null, 4m)], learned).Desi);
        Assert.Equal(2m, ReportParcelDesi.ForOrder(null, [(null, Sweater, null, 5m)], learned).Desi);
        // Hepsiburada's 1.1 and an entered 1.2 stay as they are; the tariff takes the next whole desi of them.
        Assert.Equal(1.1m, ReportParcelDesi.ForOrder(1.1m, [(null, Coat, null, 5m)], learned).Desi);
        Assert.Equal(2.4m, ReportParcelDesi.ForOrder(null, [(1.2m, Sweater, null, 2m)], learned).Desi);
    }

    [Theory]
    [InlineData("{\"deci\":1,\"totalDeci\":2,\"quantity\":2}", "2")]
    [InlineData("{\"deci\":1.4,\"quantity\":2}", "2.8")]
    [InlineData("{\"totalDeci\":\"1.5\"}", "1.5")]
    [InlineData("{\"deci\":\"1.1\",\"totalDeci\":\"1.1\",\"quantity\":1}", "1.1")]
    public void HepsiburadasLineDesiIsItsTotalDeci_ElseDeciTimesTheQuantity(string snapshot, string expected) =>
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), ReportParcelDesi.HepsiburadaLineDesi(snapshot));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"deci\":0,\"totalDeci\":0}")]
    [InlineData("{\"quantity\":1}")]
    [InlineData("{broken")]
    // B10: a comma in a number written as text is never read (RemoteJson): "1,5" is unknown, not 15.
    [InlineData("{\"totalDeci\":\"1,5\"}")]
    [InlineData("{\"totalDeci\":\"1,50\"}")]
    [InlineData("{\"totalDeci\":\"1.234,50\"}")]
    [InlineData("{\"deci\":\"1,5\",\"quantity\":2}")]
    [InlineData("{\"totalDeci\":\"\"}")]
    public void AHepsiburadaLineWithoutADesiHasNone(string? snapshot) =>
        Assert.Null(ReportParcelDesi.HepsiburadaLineDesi(snapshot));

    private static ReportParcelDesi.Parcel Parcel(decimal desi, params (Guid Product, Guid? Category, decimal Units)[] lines) =>
        new(desi, lines.Select(line => new ReportParcelDesi.ParcelLine(line.Product, line.Category, line.Units)).ToList());
}
