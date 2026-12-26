using System.Text.RegularExpressions;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The contract between what Yayınla refuses and what the publish window shows before a store can be chosen (owner, 22 Dec 2026:
// Pazarama was selectable while the send refused its brand). The window's check runs the send's own build, so a new rule reaches
// it by itself; this holds the second half: every refusal code in the publish path has its title, scope and fix in
// PublicationGapCatalog, and nothing in the path refuses outside the shared build.
public sealed partial class PublicationGapCatalogTests
{
    private const string Persistence = "src/MarketplaceHub.Infrastructure/Persistence/";

    // Everything a publication can be refused in: the platforms' composers and the rules they share.
    private static readonly string[] PublishPath =
    [
        "ProductPublicationComposer.cs", "HepsiburadaProductPublicationComposer.cs", "N11ProductPublicationComposer.cs", "PazaramaProductPublicationComposer.cs",
        "PttAvmProductPublicationComposer.cs", "ShopifyProductPublicationComposer.cs", "ProductUpdateComposer.cs", "AttributeFieldConflict.cs", "BrandMappingRequirement.cs",
        "CategoryMappingRequirement.cs", "ProductWarranty.cs", "PublicationOfferPlan.cs", "PublicationUnsentVariants.cs", "PublicationValueRefusal.cs",
        "ShopifyMovedAddress.cs"
    ];

    // A code is written as Fail("CODE", Refuse("CODE", new("CODE", ... or as a constant named …Code.
    [GeneratedRegex("""(?:\b(?:Fail|Refuse|FamilyError|PictureRefusal|ServiceError)(?:<[^()]*?>)?\(\s*|\bnew\(\s*|\bconst string \w*Code = |[?:]\s*)"(?<code>[A-Z][A-Z0-9]*(?:_[A-Z0-9]+)+)"\s*[,;:]""", RegexOptions.CultureInvariant)]
    private static partial Regex RefusalCode();

    private static readonly HashSet<string> NotRefusals = new(StringComparer.Ordinal)
    {
        "ATTRIBUTE_VALUE_LEFT_OUT", // a notice beside a send that goes (WARN), never a refusal
        "HALF_EVEN" // a price row's rounding mode
    };

    private static string Read(string file) => File.ReadAllText(Path.Combine(TestRepository.Root(), Persistence + file)).Replace("\r\n", "\n");

    private static HashSet<string> CodesOf(string source) => RefusalCode().Matches(source).Select(match => match.Groups["code"].Value).Where(code => !NotRefusals.Contains(code)).ToHashSet(StringComparer.Ordinal);

    [Fact]
    public void EveryRefusalOfThePublishPathHasItsGapInTheWindow()
    {
        var missing = PublishPath.SelectMany(file => CodesOf(Read(file)).Where(code => !PublicationGapCatalog.Knows(code)).Select(code => $"{file}: {code}"))
            .Concat(CodesOf(PublishMethods()).Where(code => !PublicationGapCatalog.Knows(code)).Select(code => $"CatalogPublicationService.cs: {code}"))
            .Order(StringComparer.Ordinal).ToList();
        Assert.True(missing.Count == 0, "Yayınla can refuse a card with these codes, but PublicationGapCatalog (PublicationReadinessContracts.cs) has no title and fix for them:\n" + string.Join("\n", missing));
    }

    [Fact]
    public void TheScanStillSeesTheRefusals()
    {
        // If the pattern stopped matching, the test above would pass with nothing read.
        Assert.Contains("CATEGORY_LEAF_REQUIRED", CodesOf(Read("PazaramaProductPublicationComposer.cs")));
        Assert.Contains("BRAND_MAPPING_REQUIRED", CodesOf(Read("BrandMappingRequirement.cs")));
        Assert.Contains("PTTAVM_VARIANT_OPTIONS_REQUIRED", CodesOf(Read("PttAvmProductPublicationComposer.cs")));
        Assert.Contains("EXTERNAL_WRITES_DISABLED", CodesOf(PublishMethods()));
        Assert.All(PublishPath.Where(file => file.EndsWith("PublicationComposer.cs", StringComparison.Ordinal)), file => Assert.True(CodesOf(Read(file)).Count >= 15, file));
    }

    [Fact]
    public void TheSendRefusesOnlyThroughTheSharedBuild()
    {
        // The body that queues a publication: a refusal written there would be unknown to the window's check.
        var source = Read("CatalogPublicationService.cs");
        var start = source.IndexOf("EnqueuePublicationAsync(Guid tenantId, Guid productId, Guid connectionId, string idempotencyKey, string correlationId, bool shopifyUpdateOnly", StringComparison.Ordinal);
        var end = source.IndexOf("\n    }\n", start, StringComparison.Ordinal);
        Assert.True(start > 0 && end > start);
        var body = source[start..end];
        Assert.Contains("BuildSendAsync(", body, StringComparison.Ordinal);
        var own = Regex.Matches(body, """\.Fail\((?<first>[^,]+),""").Select(match => match.Groups["first"].Value).Distinct().ToList();
        // cutCard and partlyCut are CutRefusalAsync's answers: the window's check reads the same rule for many cards at once
        // (WhollyCutCardsAsync, held to it by APublicationOfACutCard_IsRefusedWithWhoCutIt_AndQueuesNothing) and shows the card as there.
        Assert.All(own, first => Assert.Contains(first, new[] { "PublicationWriteInProgressCode", "update.Error!.Code", "draftResult.Error!.Code", "cutCard.Code", "partlyCut.Code" }));
        var check = source.IndexOf("LeftOut)> CheckAsync(", StringComparison.Ordinal);
        Assert.True(check > 0);
        Assert.Contains("states.WhollyCut(productId)", source[check..source.IndexOf("\n    }\n", check, StringComparison.Ordinal)], StringComparison.Ordinal);
    }

    [Fact]
    public void AGapKeepsTheSendsSentenceAndSaysWhereToFixIt()
    {
        var brand = Guid.NewGuid();
        var gap = PublicationGapCatalog.Of(new("BRAND_MAPPING_REQUIRED", "Pazarama markası eşlenmemiş.", 422), brand, null);
        Assert.Equal(("BLOCK", "MAPPING", "Marka Eşlemesi", "BRAND_MAPPING", brand), (gap.Severity, gap.Scope, gap.Title, gap.Fix, gap.BrandId!.Value));
        Assert.Equal("Pazarama markası eşlenmemiş.", gap.Message);
        // A product with no brand has nothing to map: its own field is the gap.
        Assert.Equal(("brandId", "PRODUCT_FIELD"), (PublicationGapCatalog.Of(new("BRAND_MAPPING_REQUIRED", "x", 422), null, null).Field, PublicationGapCatalog.Of(new("BRAND_MAPPING_REQUIRED", "x", 422), null, null).Fix));
        // A code nobody listed still blocks, with the send's sentence.
        var unknown = PublicationGapCatalog.Of(new("SOMETHING_NEW", "Yeni kural.", 422), brand, null);
        Assert.Equal(("BLOCK", "Yeni kural.", "NONE"), (unknown.Severity, unknown.Message, unknown.Fix));
    }

    // L44-3: a refusal about the card's own record is the product's: Eksikleri Gider names its model and the store stays countable.
    [Theory]
    [InlineData("LISTING_PROFILE_REQUIRED")]
    [InlineData("LISTING_PROFILE_DISABLED")]
    [InlineData("SHOPIFY_PRODUCT_NOT_PANEL_OWNED")]
    [InlineData("SHOPIFY_PRODUCT_ADDRESS_CHANGED")]
    [InlineData("PRODUCT_APPROVAL_CONTENT_SPLIT")]
    public void ARefusalOfTheCardItselfIsNotTheStores(string code) =>
        Assert.Equal(PublicationGapScopes.Product, PublicationGapCatalog.Of(new(code, "x", 409), null, null).Scope);

    // Where each gap is fixed and what the answer must carry for that window to open on the right place (live 22 Dec 2026: a value gap
    // came without its field, so it was shown twice and opened on another one). A new code has to be put in one of the rows.
    [Fact]
    public void EveryCodeSaysWhatItsFixOpens()
    {
        var expected = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            // The Marka Eşle window: the gap's brandId (the card's own).
            [PublicationGapFixes.BrandMapping] = ["BRAND_MAPPING_REQUIRED"],
            // The Kategori Eşle window: the gap's categoryId.
            [PublicationGapFixes.CategoryMapping] = ["CATEGORY_LEAF_REQUIRED", "CATEGORY_MAPPING_INVALID", "CATEGORY_MAPPING_REQUIRED"],
            // The category fields window: externalAttributeId and attributeName (TheRefusalNamesItsField; the two without are listed there).
            [PublicationGapFixes.AttributeMapping] = ["ATTRIBUTE_IMPORT_KEY_INVALID", "ATTRIBUTE_MAPPING_AMBIGUOUS", "ATTRIBUTE_MAPPING_REQUIRED", "ATTRIBUTE_MAPPING_STALE", "ATTRIBUTE_SNAPSHOT_REQUIRED",
                "OPTION_MAPPING_REQUIRED", "REQUIRED_ATTRIBUTE_MAPPING_REQUIRED", "WEB_COLOR_MAPPING_REQUIRED"],
            // The same window, and the value of it: localValueId and valueName too.
            [PublicationGapFixes.ValueMapping] = ["ATTRIBUTE_VALUE_MAPPING_AMBIGUOUS", "ATTRIBUTE_VALUE_MAPPING_REQUIRED"],
            // The Varyant Görselleri step.
            [PublicationGapFixes.VariantImage] = ["NEW_COLOUR_PICTURES_REQUIRED"],
            // Entegrasyonlar.
            [PublicationGapFixes.ConnectionSetting] = ["ACTIVE_CONNECTION_REQUIRED", "ENVIRONMENT_INVALID", "EXTERNAL_WRITES_DISABLED", "HEPSIBURADA_AUTHENTICATION_UNVERIFIED",
                "HEPSIBURADA_WRITE_CAPABILITY_EVIDENCE_REQUIRED", "N11_SHIPMENT_TEMPLATE_REQUIRED", PttAvmManualWritePolicy.DisabledCode, "SHOPIFY_PUBLICATION_SCOPES_REQUIRED"]
        };
        var gaps = PublicationGapCatalog.Codes.Select(code => PublicationGapCatalog.Of(new(code, "x", 422), Guid.NewGuid(), Guid.NewGuid())).ToLookup(gap => gap.Fix);
        foreach (var (fix, codes) in expected) Assert.Equal(codes.Order(StringComparer.Ordinal), gaps[fix].Select(gap => gap.Code).Order(StringComparer.Ordinal));
        // Everything else is the product's own form, on the gap's field, or has nothing to open.
        Assert.Equal(PublicationGapCatalog.Codes.Count - expected.Values.Sum(codes => codes.Length), gaps[PublicationGapFixes.ProductField].Count() + gaps[PublicationGapFixes.None].Count());
        Assert.All(gaps[PublicationGapFixes.ProductField], gap => Assert.NotEqual("", gap.Field));
        Assert.All(gaps[PublicationGapFixes.ValueMapping].Concat(gaps[PublicationGapFixes.AttributeMapping]), gap => Assert.Equal(PublicationGapScopes.Mapping, gap.Scope));
    }

    // Every refusal about a field of the store's category says which one (PublicationRefusalTarget.On), on every marketplace that maps fields.
    [Fact]
    public void TheRefusalNamesItsField()
    {
        // No field to name: the category's field list itself is not here, and a panel attribute without any mapping (its rows are left out before).
        string[] withoutField = ["ATTRIBUTE_SNAPSHOT_REQUIRED", "ATTRIBUTE_MAPPING_REQUIRED"];
        var aboutFields = PublicationGapCatalog.Codes.Where(code => PublicationGapCatalog.Of(new(code, "x", 422), Guid.NewGuid(), Guid.NewGuid()).Field is "attributes" or "attributeValues").Append("OPTION_VALUE_MAPPING_REQUIRED").Except(withoutField).ToHashSet(StringComparer.Ordinal);
        var seen = 0;
        var silent = new List<string>();
        foreach (var file in PublishPath.Where(file => file.EndsWith("Composer.cs", StringComparison.Ordinal)))
        {
            var source = Read(file);
            var refusals = RefusalCode().Matches(source).Where(match => aboutFields.Contains(match.Groups["code"].Value)).Select(match => (match.Index, Code: match.Groups["code"].Value))
                .Concat(Regex.Matches(source, @"Fail\(PublicationValueRefusal\.Code,").Select(match => (match.Index, Code: PublicationValueRefusal.Code)));
            foreach (var match in refusals)
            {
                seen++;
                var end = source.IndexOf(";\n", match.Index, StringComparison.Ordinal);
                if (!source[match.Index..end].Contains(".On(", StringComparison.Ordinal)) silent.Add($"{file}:{source[..match.Index].Count(letter => letter == '\n') + 1} {match.Code}");
            }
        }
        Assert.True(seen >= 30, $"only {seen} refusals seen; the pattern no longer matches");
        Assert.True(silent.Count == 0, "These refusals do not say which field they are about (.On(field, …)), so the publish window cannot open it:\n" + string.Join("\n", silent));
    }

    [Fact]
    public void ARefusalOverSeveralFieldsIsAGapForEach()
    {
        var refusal = new ServiceError("REQUIRED_ATTRIBUTE_MISSING", "Kumaş ve Yaka eksik.", 422, new Dictionary<string, string[]>
        {
            [PublicationRefusalFields.ExternalAttribute] = ["12", "34"],
            [PublicationRefusalFields.AttributeName] = ["Kumaş", "Yaka"]
        });
        Assert.Equal([("12", "Kumaş"), ("34", "Yaka")], PublicationGapCatalog.AllOf(refusal, null, null).Select(gap => (gap.ExternalAttributeId, gap.AttributeName)));
        Assert.Single(PublicationGapCatalog.AllOf(new("REQUIRED_ATTRIBUTE_MISSING", "x", 422), null, null));
    }

    // A typed value the store does not list has no panel value to map: the product's form chooses a listed one; a value beside it is mapped.
    [Fact]
    public void ATypedValueIsFixedOnTheProduct()
    {
        var value = Guid.NewGuid();
        var refusal = new ServiceError("ATTRIBUTE_VALUE_MAPPING_REQUIRED", "x", 422, new Dictionary<string, string[]>
        {
            [PublicationRefusalFields.ExternalAttribute] = ["12", "34"],
            [PublicationRefusalFields.AttributeName] = ["Kumaş", "Yaka"],
            [PublicationRefusalFields.LocalValue] = ["", value.ToString()]
        });
        Assert.Equal([("12", PublicationGapFixes.ProductField), ("34", PublicationGapFixes.ValueMapping)], PublicationGapCatalog.AllOf(refusal, null, null).Select(gap => (gap.ExternalAttributeId, gap.Fix)));
    }

    // The store checks and the shared build of CatalogPublicationService.
    private static string PublishMethods()
    {
        var source = Read("CatalogPublicationService.cs");
        var start = source.IndexOf("BuildSendAsync(Guid tenantId", StringComparison.Ordinal);
        var end = source.IndexOf("internal async Task CheckUnsavedAsync", StringComparison.Ordinal);
        Assert.True(start > 0 && end > start, "The shared publish build moved; point this test at it.");
        return source[start..end];
    }
}
