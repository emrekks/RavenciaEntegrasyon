using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// ARC-011, F1: the summary lines of the measuring shadows are Information lines, and the exit conditions are read from them on live. The
// production log set-up (the Serilog calls of both Programs, the appsettings files and the compose environment) must therefore never cut
// Information for the category of TenantFilterShadowStartup (MarketplaceHub.Infrastructure.Persistence.*): a level override on a prefix of that
// category, a raised global minimum or a Logging:LogLevel entry above Information would silence the line without any test noticing.
public sealed partial class ProductionLogLevelsShadowArchitectureTests
{
    private const string Category = "MarketplaceHub.Infrastructure.Persistence.TenantFilterShadowStartup";
    private static readonly string[] Quiet = ["Warning", "Error", "Fatal", "Critical", "None"];

    [GeneratedRegex(@"MinimumLevel\s*\.\s*Override\(\s*""([^""]+)""\s*,\s*(?:Serilog\.Events\.)?LogEventLevel\.(\w+)")]
    private static partial Regex OverrideCall();

    [GeneratedRegex(@"MinimumLevel\s*\.\s*(Warning|Error|Fatal)\s*\(|MinimumLevel\s*\.\s*Is\(\s*(?:Serilog\.Events\.)?LogEventLevel\.(Warning|Error|Fatal)")]
    private static partial Regex RaisedGlobal();

    private static bool Covers(string prefix) => Category.Equals(prefix, StringComparison.Ordinal) || Category.StartsWith(prefix + ".", StringComparison.Ordinal) || prefix == "Default";

    [Theory]
    [InlineData("Api")]
    [InlineData("Worker")]
    public void Program_does_not_cut_Information_for_the_shadow_summary(string project)
    {
        var program = File.ReadAllText(Path.Combine(TestRepository.Root(), "src", $"MarketplaceHub.{project}", "Program.cs"));
        Assert.Contains("RenderedCompactJsonFormatter", program, StringComparison.Ordinal);   // the console sink the live log is read from
        var overrides = OverrideCall().Matches(program).Select(x => (Category: x.Groups[1].Value, Level: x.Groups[2].Value)).ToList();
        Assert.NotEmpty(overrides);   // the scan sees the calls it is meant to judge
        Assert.All(overrides.Where(x => Covers(x.Category)), x => Assert.DoesNotContain(x.Level, Quiet));
        Assert.False(RaisedGlobal().IsMatch(program), $"{project}/Program.cs raises the global Serilog minimum level above Information: the shadow summary lines would be cut.");
    }

    [Theory]
    [InlineData("Api")]
    [InlineData("Worker")]
    public void Appsettings_do_not_cut_Information_for_the_shadow_summary(string project)
    {
        foreach (var file in Directory.EnumerateFiles(Path.Combine(TestRepository.Root(), "src", $"MarketplaceHub.{project}"), "appsettings*.json"))
        {
            if (Path.GetFileName(file).Contains("Development", StringComparison.Ordinal)) continue;
            using var document = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            foreach (var section in new[] { "Logging", "Serilog" })
            {
                if (!document.RootElement.TryGetProperty(section, out var logging)) continue;
                var levels = logging.EnumerateObject().Where(x => x.NameEquals("LogLevel") || x.NameEquals("MinimumLevel")).SelectMany(x => Flatten(x.Value)).ToList();
                Assert.All(levels.Where(x => Covers(x.Category)), x => Assert.DoesNotContain(x.Level, Quiet));
            }
        }
    }

    private static IEnumerable<(string Category, string Level)> Flatten(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String) { yield return ("Default", element.GetString() ?? ""); yield break; }
        if (element.ValueKind != JsonValueKind.Object) yield break;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String) yield return (property.Name, property.Value.GetString() ?? "");
            else foreach (var inner in Flatten(property.Value)) yield return inner;
        }
    }

    [Fact]
    public void The_compose_file_sets_no_log_level_for_the_containers()
    {
        var compose = File.ReadAllText(Path.Combine(TestRepository.Root(), "deploy", "compose", "compose.production.yaml"));
        Assert.DoesNotMatch(@"(?im)^\s*(Logging__|Serilog__)\S*\s*:\s*""?(Warning|Error|Fatal|Critical|None)", compose);
    }
}
