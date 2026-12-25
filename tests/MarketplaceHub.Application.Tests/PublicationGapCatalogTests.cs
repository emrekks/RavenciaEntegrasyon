using System.Text.RegularExpressions;
using MarketplaceHub.Application;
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
        // cutCard and partlyCut are CutRefusalAsync's answers: the window's check asks the same method and reads the card as there.
        Assert.All(own, first => Assert.Contains(first, new[] { "PublicationWriteInProgressCode", "update.Error!.Code", "draftResult.Error!.Code", "cutCard.Code", "partlyCut.Code" }));
        var check = source.IndexOf("LeftOut)> CheckAsync(", StringComparison.Ordinal);
        Assert.True(check > 0);
        Assert.Contains("PublicationUnsentVariants.CutRefusalAsync(", source[check..source.IndexOf("\n    }\n", check, StringComparison.Ordinal)], StringComparison.Ordinal);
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
