using System.Text.RegularExpressions;
using Xunit;
using Xunit.Abstractions;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// Class split plan (11 Dec 2026, §5): the four large classes are being taken apart into real classes, not into more
// partial files. Spreading a class over more partials, or moving code back into them, would shrink every per-file
// measure while the class stays as big as before; so the number of partial files of each class and the code lines those files
// hold together (comments and blank lines are free) may only go down. A slice that moves code out lowers its numbers here.
// These five are named because the plan splits them and some are already far under any limit; every other class in src/ is
// held by ClassSizeRatchetTests (any type over 800 lines over all its partial files, ClassSizeBaseline.txt).
public sealed partial class PartialClassRatchetTests(ITestOutputHelper output)
{
    private static readonly Dictionary<string, int> FileBaseline = new(StringComparer.Ordinal)
    {
        ["CatalogService"] = 1,
        ["InvoicingBillingService"] = 1,
        ["InvoicingJobProcessor"] = 1,
        // 13 Dec 2026: the policy catalogue went into a second file to bring ScheduledJobProducer.cs under the file limit; the class
        // may not spread over more partials (split further into real classes).
        ["ScheduledJobProducer"] = 2,
        ["Worker"] = 2,
    };

    private static readonly Dictionary<string, int> LineBaseline = new(StringComparer.Ordinal)
    {
        // Code lines since 20 Dec 2026 (they were all lines before: 163, 145, 1508, 128, 129).
        ["CatalogService"] = 115,
        ["InvoicingBillingService"] = 110,
        ["ScheduledJobProducer"] = 1168,
        ["InvoicingJobProcessor"] = 106,
        ["Worker"] = 108,
    };

    [GeneratedRegex(@"\bpartial\s+class\s+(?<name>CatalogService|InvoicingBillingService|InvoicingJobProcessor|ScheduledJobProducer|Worker)\b")]
    private static partial Regex PartialDeclaration();

    [Fact]
    public void The_partial_files_of_the_large_classes_only_shrink()
    {
        var (files, _) = Measure();
        ArchitectureSource.AssertNotGrown(ArchitectureSource.Compare(files, FileBaseline), nameof(PartialClassRatchetTests),
            "a large class gained a partial file; move code into a real class instead", output);
    }

    [Fact]
    public void The_lines_of_the_large_classes_partial_files_only_shrink()
    {
        var (_, lines) = Measure();
        ArchitectureSource.AssertNotGrown(ArchitectureSource.Compare(lines, LineBaseline), nameof(PartialClassRatchetTests),
            "the partial files of a large class grew; move code into a real class instead", output);
    }

    [Fact]
    public void Every_measured_class_is_still_found()
    {
        var (files, _) = Measure();
        Assert.All(FileBaseline.Keys, name => Assert.True(files.GetValueOrDefault(name) > 0, $"No partial file of {name} found; the scan no longer sees it."));
    }

    private static (Dictionary<string, int> Files, Dictionary<string, int> Lines) Measure()
    {
        var files = new Dictionary<string, int>(StringComparer.Ordinal);
        var lines = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (_, code) in ArchitectureSource.Files("src"))
        {
            var names = PartialDeclaration().Matches(code).Select(match => match.Groups["name"].Value).Distinct(StringComparer.Ordinal);
            foreach (var name in names)
            {
                files[name] = files.GetValueOrDefault(name) + 1;
                lines[name] = lines.GetValueOrDefault(name) + CodeSizeScan.CodeLineCount(code);
            }
        }
        return (files, lines);
    }
}
