using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Audit 2026-12-06 COD-009: the marketplace display names live in MarketplaceDisplayNames only.
public sealed partial class MarketplaceDisplayNamesTests
{
    [Theory]
    [InlineData("TRENDYOL", "Trendyol")]
    [InlineData("HEPSIBURADA", "Hepsiburada")]
    [InlineData("N11", "N11")]
    [InlineData("PAZARAMA", "Pazarama")]
    [InlineData("PTTAVM", "PttAVM")]
    [InlineData("SHOPIFY", "Shopify")]
    public void Names_every_marketplace_as_before(string code, string name) => Assert.Equal(name, MarketplaceDisplayNames.Of(code));

    [Fact]
    public void An_unlisted_code_takes_the_callers_fallback()
    {
        Assert.Null(MarketplaceDisplayNames.Of("trendyol"));
        Assert.Null(MarketplaceDisplayNames.Of(null));
        Assert.Equal("Pazaryeri", MarketplaceDisplayNames.Of("OTHER", "Pazaryeri"));
    }

    [GeneratedRegex("\"(?:TRENDYOL|HEPSIBURADA|N11|PAZARAMA|PTTAVM|SHOPIFY)\"\\]?\\s*(?:=>|=)\\s*\"(?:Trendyol|Hepsiburada|N11|Pazarama|PttAVM|Shopify)\"", RegexOptions.CultureInvariant)]
    private static partial Regex CodeToName();

    [Fact]
    public void No_source_file_keeps_a_code_to_display_name_table_of_its_own()
    {
        var root = TestRepository.Root();
        var found = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.Contains("/obj/", StringComparison.Ordinal) || relative.Contains("/bin/", StringComparison.Ordinal)
                || relative.EndsWith("/MarketplaceDisplayNames.cs", StringComparison.Ordinal)) continue;
            var number = 0;
            foreach (var line in File.ReadLines(file))
            {
                number++;
                if (CodeToName().IsMatch(line)) found.Add($"{relative}:{number}: {line.Trim()}");
            }
        }
        Assert.True(found.Count == 0, "Name a marketplace through MarketplaceDisplayNames.Of instead of a table of its own:\n" + string.Join("\n", found));
    }
}
