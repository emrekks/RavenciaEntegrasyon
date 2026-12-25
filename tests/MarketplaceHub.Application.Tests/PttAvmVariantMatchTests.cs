using System.Xml.Linq;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;
using static MarketplaceHub.Infrastructure.Persistence.PttAvmVariantMatch;

namespace MarketplaceHub.Application.Tests;

// Which panel variants PTT AVM's variant list links (owner, 25 Dec 2026: by barcode; what PTT AVM does not list never).
public sealed class PttAvmVariantMatchTests
{
    private static readonly IReadOnlySet<string> None = new HashSet<string>();

    private static ProductVariant Panel(string code, string colour, string size, string? barcode = null, string model = "MZ015U") => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = Guid.NewGuid(),
        ProductId = Guid.NewGuid(),
        Sku = code,
        SkuNormalized = code,
        Barcode = barcode ?? code,
        ModelCode = model,
        OptionSignature = $"Renk: {colour} | Beden: {size}"
    };

    private static RemoteCatalogVariant Coded(string barcode, params (string Name, string Value)[] options) =>
        new(barcode, barcode, barcode, "MZ015U", options.ToDictionary(option => option.Name, option => option.Value), false, 500m, null, 10m, 3m, "TRY", "{}");

    private static RemoteCatalogVariant Named(string barcode, string name) => Coded(barcode, ("Varyant", name));

    private static RemoteCatalogVariant Value(string id, string value) =>
        new($"MZ015U/{id}", $"MZ015U-{value}", null, "MZ015U", new Dictionary<string, string> { ["Varyant"] = value }, false, 500m, null, 10m, 9m, "TRY", "{}");

    private static Result Match(IReadOnlyList<RemoteCatalogVariant> rows, IReadOnlyList<ProductVariant> model, IReadOnlyList<ProductVariant>? others = null, IReadOnlySet<string>? repeated = null, params ProductVariant[] linked) =>
        Decide(rows, model, [.. model.Concat(others ?? []).Where(variant => rows.Any(row => row.Barcode is not null && Holds(variant, row.Barcode)))], repeated ?? None, linked.ToDictionary(variant => variant.Id, variant => variant.OptionSignature));

    [Fact]
    public void ABarcode_LinksTheVariant_WhateverPttAvmCallsTheColour()
    {
        var (indigo, black, mustard) = (Panel("MZ015U29", "İndigo", "XL"), Panel("MZ015U02", "Siyah", "XL"), Panel("MZ015U19", "HARDAL-RENGI", "S"));
        var verdicts = Match([Named("MZ015U29", "Lacivert / XL"), Named("MZ015U02", "SİYAH / XL")], [indigo, black, mustard]).Verdicts;
        Assert.Equal([Outcome.Linkable, Outcome.Linkable, Outcome.NotListed], verdicts.Select(verdict => verdict.Outcome));
        // Only a name that differs is kept; the same name in other letters is the panel's.
        Assert.Equal("Renk: Lacivert | Beden: XL", verdicts[0].OwnOptions);
        Assert.Null(verdicts[1].OwnOptions);
    }

    [Fact]
    public void EveryShapeOfPttAvmsNames_IsReadAsColourAndSize()
    {
        var panel = Panel("A1", "İndigo", "XL");
        string? Own(params (string, string)[] options) => Assert.Single(Match([Coded("A1", options)], [panel]).Verdicts) is { Outcome: Outcome.Linkable } verdict ? verdict.OwnOptions : "refused";
        Assert.Equal("Renk: Lacivert | Beden: XL", Own(("Varyant", "Lacivert / XL")));
        Assert.Equal("Renk: Lacivert | Beden: XL", Own(("Varyant", "XL/Lacivert")));
        Assert.Equal("Renk: Lacivert | Beden: XL", Own(("Varyant 1", "XL"), ("Varyant 2", "Lacivert")));
        Assert.Equal("Renk: Lacivert | Beden: XL", Own(("RENK", "Lacivert"), ("BEDEN", "XL"), ("Varyant", "Lacivert / XL")));
        Assert.Equal("Renk: İndigo | Beden: 2XL", Own(("Varyant", "İndigo / 2XL")));
        // Neither part is the panel's, a part is missing, or there is no name: nothing is guessed.
        Assert.Equal("refused", Own(("Varyant", "Lacivert / 42")));
        Assert.Equal("refused", Own(("Varyant", "Lacivert")));
        Assert.Equal("refused", Own());
    }

    // The entry as PTT AVM's own reader hands it over.
    [Fact]
    public void ACodedEntry_ReadFromTheVariantList_LinksByItsBarcode()
    {
        var entry = XElement.Parse("<Variant><VariantBarkod>MZ015U29</VariantBarkod><VariantName>Lacivert / XL</VariantName><Quantity>3</Quantity><VariantId>9</VariantId></Variant>");
        var read = Assert.Single(PttAvmVariantMapper.Read(entry));
        var row = Coded(read.Barcode!) with { Options = read.Options };
        Assert.Equal(Outcome.Linkable, Assert.Single(Match([row], [Panel("MZ015U29", "İndigo", "XL")]).Verdicts).Outcome);
    }

    [Fact]
    public void ABarcodeOnTwoPanelVariants_OrTwiceAtPttAvm_LinksNothing()
    {
        var (first, second) = (Panel("A1", "Siyah", "S", "869"), Panel("A2", "Siyah", "M", "869"));
        Assert.All(Match([Named("869", "Siyah / S")], [first, second]).Verdicts, verdict => Assert.Equal(Outcome.Listed, verdict.Outcome));
        var elsewhere = Panel("B1", "Siyah", "S", "869", "OTHER");
        var result = Match([Named("869", "Siyah / S")], [first], [elsewhere]);
        Assert.Equal(Outcome.Listed, Assert.Single(result.Verdicts).Outcome);
        Assert.Equal(elsewhere.Id, Assert.Single(result.Outside).Variant.Id);
        Assert.Equal(Outcome.Listed, Assert.Single(Match([Named("869", "Siyah / S"), Named("869", "Siyah / M")], [first]).Verdicts).Outcome);
        Assert.Equal(Outcome.Listed, Assert.Single(Match([Named("869", "Siyah / S")], [first], repeated: new HashSet<string> { "869" }).Verdicts).Outcome);
    }

    [Fact]
    public void RepeatedBarcodes_CountsTwoRowsOrTwoProducts_NeverOneProductReadTwice()
    {
        RemoteCatalogProduct Product(string id, params string[] barcodes) => new(id, id, id, "", null, null, null, null, [], [.. barcodes.Select(barcode => Named(barcode, "Siyah / S"))], "{}");
        Assert.Equal(["B", "C"], RepeatedBarcodes([Product("1", "A", "B"), Product("1", "A", "B"), Product("2", "B"), Product("3", "C", "c")]).Order());
    }

    // PTT AVM is addressed by colour and size, so a name another variant of the model goes by is never given twice.
    [Fact]
    public void TwoVariantsUnderOnePttAvmName_AreNotLinked()
    {
        var (indigo, navy) = (Panel("A1", "İndigo", "XL"), Panel("A2", "Lacivert", "XL"));
        var rows = new[] { Named("A1", "Lacivert / XL"), Named("A2", "Lacivert / XL") };
        Assert.All(Match(rows, [indigo, navy]).Verdicts, verdict => Assert.Equal(Outcome.Listed, verdict.Outcome));
        // The one already linked keeps its place, the new one is refused.
        var verdicts = Match(rows, [indigo, navy], linked: navy).Verdicts;
        Assert.Equal((Outcome.Listed, Outcome.Linkable), (verdicts[0].Outcome, verdicts[1].Outcome));
    }

    [Fact]
    public void AnUnreadList_LinksOnlyAModelOfOneVariant()
    {
        var row = new RemoteCatalogVariant("MZ015U", "MZ015U", "MZ015U", null, new Dictionary<string, string>(), false, 500m, null, 10m, 9m, "TRY", "{}");
        Assert.Equal(Outcome.Linkable, Assert.Single(Match([row], [Panel("A1", "Siyah", "S")]).Verdicts).Outcome);
        Assert.All(Match([row], [Panel("A1", "Siyah", "S"), Panel("A2", "Siyah", "M")]).Verdicts, verdict => Assert.Equal(Outcome.Unclear, verdict.Outcome));
    }

    // Today's way of a list without barcodes: values alone prove a variant only where its colour or its size is the only one.
    [Fact]
    public void AListOfValues_LinksOnlyWhatItProves()
    {
        var model = new[] { Panel("A1", "Siyah", "S"), Panel("A2", "Siyah", "M"), Panel("A3", "Bordo", "S") };
        Assert.Equal([Outcome.Linkable, Outcome.Linkable, Outcome.NotListed], Match([Value("1", "Siyah"), Value("2", "S"), Value("3", "M")], model).Verdicts.Select(verdict => verdict.Outcome));
        Assert.Equal([Outcome.Linkable, Outcome.NotListed, Outcome.Linkable], Match([Value("1", "Siyah"), Value("2", "Bordo"), Value("3", "S")], model).Verdicts.Select(verdict => verdict.Outcome));
        // Two colours and two sizes: which size each colour has is not said. A colour the panel lacks counts too.
        Assert.All(Match([Value("1", "Siyah"), Value("2", "Bordo"), Value("3", "S"), Value("4", "M")], model).Verdicts, verdict => Assert.Equal(Outcome.Listed, verdict.Outcome));
        Assert.Equal(Outcome.Listed, Match([Value("1", "Siyah"), Value("2", "Haki"), Value("3", "S"), Value("4", "M")], model).Verdicts[0].Outcome);
        Assert.All(Match([Value("1", "Siyah"), Value("2", "S")], [Panel("A1", "Siyah", "S"), Panel("A2", "Siyah", "S")]).Verdicts, verdict => Assert.Equal(Outcome.Listed, verdict.Outcome));
    }

    // A swap leaves each its own name; a new name another variant keeps is refused, and so is one that takes the refused one's old name.
    [Fact]
    public void ARename_IsRefusedWhereAnotherVariantGoesUnderTheName()
    {
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        static string Named(string colour) => $"Renk: {colour} | Beden: S";
        var sentAs = new Dictionary<Guid, string> { [ids[0]] = Named("Siyah"), [ids[1]] = Named("Lacivert"), [ids[2]] = Named("Bordo") };
        Assert.Empty(PttAvmVariantMatch.RefusedRenames(sentAs, new Dictionary<Guid, string> { [ids[0]] = Named("Lacivert"), [ids[1]] = Named("Siyah") }));
        Assert.Equal(new HashSet<Guid> { ids[0], ids[1] }, PttAvmVariantMatch.RefusedRenames(sentAs, new Dictionary<Guid, string> { [ids[0]] = Named("Bordo"), [ids[1]] = Named("Siyah") }));
    }

    // İşlem Takibi names the job by this (job-presentation.ts, "Eşleme Özeti").
    [Theory]
    [InlineData("""{"mappingOnly":true,"mappingPreview":true}""", "MAPPING_PREVIEW")]
    [InlineData("""{"mappingOnly":true,"mappingPreview":false}""", null)]
    [InlineData("""{"resourceType":"BRANDS"}""", "BRANDS")]
    public void TheSummaryJob_IsToldApartFromAProductPull(string payload, string? resource) =>
        Assert.Equal(resource, JobOperationsService.PayloadResource(payload));
}
