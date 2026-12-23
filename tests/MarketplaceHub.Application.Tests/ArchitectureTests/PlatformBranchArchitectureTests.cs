using System.Text;
using System.Text.RegularExpressions;
using MarketplaceHub.Application.Tests.Contracts;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// Big job 8 (platform profile), round 3 / independent score 6 (12 Dec 2026), item 8: the raw literals and the switch
// defaults have ratchets, the number of places that branch on a marketplace did not. This counts, per file, the places
// where code decides by a platform code (PlatformCodes.X or a raw "TRENDYOL"-style literal, the e-invoice provider
// included), and the count may only shrink. One place counts once:
//   comparison   x == PlatformCodes.N11, PlatformCodes.N11 != x (each operand; a LINQ filter on the platform counts too)
//   equals       string.Equals(x, PlatformCodes.N11, …), x.Equals(PlatformCodes.N11, …), PlatformCodes.N11.Equals(x, …)
//   is pattern   x is PlatformCodes.A or PlatformCodes.B, x is not (PlatformCodes.A or …) (one per pattern)
//   switch arm   PlatformCodes.A or PlatformCodes.B => … (one per arm; a `when` guard is read as code)
//   case label   case PlatformCodes.A: / case PlatformCodes.A or PlatformCodes.B: (one per label)
// So adding a code to an existing `is` list or arm does not raise the count; a new comparison, pattern, arm or label does.
// Not counted (false positives, decided 13 Dec 2026): a code passed or returned as a value (an argument, a ternary result,
// an initializer such as Code = PlatformCodes.X or [PlatformCodes.X] = …), a fixed set of codes ([A, B] or a HashSet, read
// with Contains: a data list, the next step for a profile flag), comments and text (ArchitectureSource blanks them), the
// constants' own declarations, PlatformProfile.cs (the table a branch moves into) and the adapter folders (the per-platform
// place a branch may move into; they name their own platform). Tests are not scanned (src only, Migrations skipped).
// The baseline is PlatformBranchBaseline.txt (one file per line, so branches that lower different files merge cleanly). A
// file that gains a branch, or a new file with one, fails; a fall is only printed. To lower the file after a move:
//   MARKETPLACEHUB_WRITE_PLATFORM_BRANCH_BASELINE=1 dotnet test tests/MarketplaceHub.Application.Tests --filter PlatformBranchArchitectureTests
// It refuses to raise or add a line; a person who decides a branch must stay adds it by hand with a `# why` comment above.
public sealed partial class PlatformBranchArchitectureTests(Xunit.Abstractions.ITestOutputHelper output)
{
    internal enum Form { Comparison, EqualsCall, IsPattern, SwitchArm, CaseLabel }

    [GeneratedRegex("\"(TRENDYOL|HEPSIBURADA|N11|PAZARAMA|PTTAVM|SHOPIFY|TRENDYOL_EFATURAM)\"|\\bPlatformCodes\\.(Trendyol|Hepsiburada|N11|Pazarama|PttAvm|Shopify|TrendyolEFaturam)\\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex PlatformCode();

    [GeneratedRegex(@"\bswitch\b", RegexOptions.CultureInvariant)]
    private static partial Regex SwitchKeyword();

    [GeneratedRegex(@"(?<![\w.])case\s+(?<label>[^:]*?)\s*:", RegexOptions.CultureInvariant)]
    private static partial Regex CaseLabel();

    [GeneratedRegex(@"\bwhen\b", RegexOptions.CultureInvariant)]
    private static partial Regex When();

    [GeneratedRegex(@"(?<![\w.])(?<word>[A-Za-z_]\w*)$", RegexOptions.CultureInvariant)]
    private static partial Regex WordBefore();

    // The name of a called method, also as a member (string.Equals, x.Equals, StringComparer.Ordinal.Equals).
    [GeneratedRegex(@"(?<word>[A-Za-z_]\w*)$", RegexOptions.CultureInvariant)]
    private static partial Regex Callee();

    // Every platform code in a branch position: its line and form.
    internal static List<(int Line, Form Form)> Scan(string code)
    {
        // A switch arm or case label counts once, however many codes its pattern names.
        var inPattern = new Dictionary<int, (int Pattern, Form Form)>();
        var codes = PlatformCode().Matches(code);
        var number = 0;
        foreach (var (from, to, form) in SwitchPatterns(code))
        {
            foreach (Match match in codes)
                if (match.Index >= from && match.Index < to) inPattern.TryAdd(match.Index, (number, form));
            number++;
        }
        var seen = new HashSet<int>();
        var found = new List<(int Line, Form Form)>();
        foreach (Match match in codes)
        {
            Form? form = inPattern.TryGetValue(match.Index, out var pattern)
                ? seen.Add(pattern.Pattern) ? pattern.Form : null
                : Operand(code, match.Index, match.Index + match.Length);
            if (form is { } counted) found.Add((ArchitectureSource.LineOf(code, match.Index), counted));
        }
        return found;
    }

    // The pattern part (before `=>` or `:`, cut at `when`) of every switch arm and case label.
    private static IEnumerable<(int From, int To, Form Form)> SwitchPatterns(string code)
    {
        foreach (Match keyword in SwitchKeyword().Matches(code))
        {
            var at = keyword.Index + keyword.Length;
            while (at < code.Length && char.IsWhiteSpace(code[at])) at++;
            if (at >= code.Length) continue;
            var statement = code[at] == '(';
            if (statement)
            {
                at = ArchitectureSource.Closing(code, at) + 1;
                while (at < code.Length && char.IsWhiteSpace(code[at])) at++;
            }
            if (at >= code.Length || code[at] != '{') continue;
            var bodyStart = at + 1;
            var body = code[bodyStart..ArchitectureSource.Closing(code, at)];
            if (statement)
            {
                // Only this switch's labels: nested blocks are blanked first.
                var top = new char[body.Length];
                var depth = 0;
                for (var i = 0; i < body.Length; i++)
                {
                    if (body[i] is '(' or '[' or '{') depth++;
                    top[i] = depth == 0 ? body[i] : ' ';
                    if (body[i] is ')' or ']' or '}') depth--;
                }
                foreach (Match label in CaseLabel().Matches(new string(top)))
                {
                    var group = label.Groups["label"];
                    yield return (bodyStart + group.Index, bodyStart + group.Index + PatternLength(group.Value), Form.CaseLabel);
                }
                continue;
            }
            var from = 0;
            foreach (var arm in ArchitectureSource.SplitTopLevel(body, ','))
            {
                var arrow = ArchitectureSource.TopLevelArrow(arm);
                if (arrow >= 0) yield return (bodyStart + from, bodyStart + from + PatternLength(arm[..arrow]), Form.SwitchArm);
                from += arm.Length + 1;
            }
        }
    }

    private static int PatternLength(string pattern)
    {
        var guard = When().Match(pattern);
        return guard.Success ? guard.Index : pattern.Length;
    }

    // A code outside a switch pattern: compared with == / !=, an Equals argument or receiver, or in an `is` pattern.
    private static Form? Operand(string code, int start, int end)
    {
        var after = end;
        while (after < code.Length && code[after] is ' ' or '\t' or '\r' or '\n') after++;
        if (After(code, after, "==") || After(code, after, "!=")) return Form.Comparison;
        if (After(code, after, ".Equals(")) return Form.EqualsCall;

        // Walk back over the rest of a pattern (other codes, not / or / and, opening parentheses).
        var at = start;
        var continued = false;
        while (true)
        {
            while (at > 0 && char.IsWhiteSpace(code[at - 1])) at--;
            if (at > 0 && code[at - 1] == '(')
            {
                at--;
                var callee = Callee().Match(code[Math.Max(0, at - 64)..at].TrimEnd());
                if (callee.Success && callee.Groups["word"].Value == "Equals") return Form.EqualsCall;
                if (callee.Success && callee.Groups["word"].Value is not ("is" or "not" or "or" or "and" or "case")) break;
                continue;
            }
            var word = WordBefore().Match(code[Math.Max(0, at - 64)..at]);
            if (word.Success && word.Groups["word"].Value is "not" or "or" or "and") { at -= word.Length; continue; }
            var previous = PreviousCode(code, at);
            if (previous is { } other) { at = other; continued = true; continue; }
            // An `is` pattern counts once, at its first code.
            if (word.Success && word.Groups["word"].Value == "is") return continued ? null : Form.IsPattern;
            if (word.Success && word.Groups["word"].Value == "case") return continued ? null : Form.CaseLabel;
            break;
        }
        if (at >= 2 && code[at - 1] == '=' && code[at - 2] is '=' or '!') return Form.Comparison;
        return InsideEqualsCall(code, start) ? Form.EqualsCall : null;
    }

    private static bool After(string code, int at, string text) => string.CompareOrdinal(code, at, text, 0, text.Length) == 0;

    // The start of a platform code that ends at `at`, if one does.
    private static int? PreviousCode(string code, int at)
    {
        var window = code[Math.Max(0, at - 40)..at];
        var match = PlatformCode().Matches(window).LastOrDefault();
        return match is not null && match.Index + match.Length == window.Length ? at - window.Length + match.Index : null;
    }

    // An argument of Equals(…) at the top level of its argument list: string.Equals(x, PlatformCodes.N11, …).
    private static bool InsideEqualsCall(string code, int start)
    {
        var depth = 0;
        for (var at = start - 1; at >= 0; at--)
        {
            var c = code[at];
            if (c == ';') return false;
            if (c is ')' or ']' or '}') depth++;
            else if (c is '[' or '{') { if (depth == 0) return false; depth--; }
            else if (c == '(')
            {
                if (depth > 0) { depth--; continue; }
                var callee = Callee().Match(code[Math.Max(0, at - 64)..at].TrimEnd());
                return callee.Success && callee.Groups["word"].Value == "Equals";
            }
        }
        return false;
    }

    [Theory]
    [InlineData("if (x == PlatformCodes.N11 || PlatformCodes.Shopify != y) a();", "Comparison,Comparison")]
    [InlineData("var a = items.Where(c => c.PlatformCode == PlatformCodes.Trendyol);", "Comparison")]
    [InlineData("var a = string.Equals(x, PlatformCodes.N11, StringComparison.Ordinal);", "EqualsCall")]
    [InlineData("var a = x.Equals(PlatformCodes.N11, StringComparison.Ordinal) || PlatformCodes.PttAvm.Equals(x);", "EqualsCall,EqualsCall")]
    [InlineData("var a = string.Equals(Normalize(x), PlatformCodes.N11, StringComparison.Ordinal);", "EqualsCall")]
    [InlineData("var a = x is PlatformCodes.N11 or PlatformCodes.Pazarama;", "IsPattern")]
    [InlineData("var a = x is not (PlatformCodes.N11 or PlatformCodes.PttAvm);", "IsPattern")]
    [InlineData("var a = x switch { PlatformCodes.N11 or PlatformCodes.PttAvm => 1, PlatformCodes.Shopify => 2, _ => throw new X() };", "SwitchArm,SwitchArm")]
    [InlineData("var a = (x, y) switch { (PlatformCodes.N11, true) => 1, _ => 0 };", "SwitchArm")]
    [InlineData("var a = x switch { var p when p == PlatformCodes.N11 => 1, _ => 0 };", "Comparison")]
    [InlineData("switch (x) { case PlatformCodes.Trendyol: a(); break; case PlatformCodes.N11 or PlatformCodes.Shopify: b(); break; }", "CaseLabel,CaseLabel")]
    [InlineData("var a = x == \"TRENDYOL\" || x == \"TRENDYOL_EFATURAM\";", "Comparison,Comparison")]
    // Values, sets, initializers, comments and text are no branch.
    [InlineData("Run(PlatformCodes.N11, x); var s = ok ? PlatformCodes.Shopify : PlatformCodes.Trendyol;", "")]
    [InlineData("var set = new[] { PlatformCodes.N11, PlatformCodes.PttAvm }; var d = new Dictionary<string, int> { [PlatformCodes.N11] = 1 };", "")]
    [InlineData("var p = new Profile { Code = PlatformCodes.N11 }; if (set.Contains(PlatformCodes.N11)) a();", "")]
    [InlineData("// x == PlatformCodes.N11\nvar s = \"x == PlatformCodes.N11\"; var t = $\"{a} == PlatformCodes.N11\";", "")]
    [InlineData("var a = Map(x) == Other.N11;", "")]
    public void The_count_sees_platform_branches_only(string source, string expected)
    {
        var forms = string.Join(",", Scan(ArchitectureSource.Code(source)).Select(hit => hit.Form));
        Assert.Equal(expected, forms);
    }

    private static bool Counted(string file) =>
        !file.Contains("/Adapters/", StringComparison.Ordinal) && !file.EndsWith("/PlatformProfile.cs", StringComparison.Ordinal);

    private static Dictionary<string, List<(int Line, Form Form)>> Measure() =>
        ArchitectureSource.Files("src").Where(file => Counted(file.File))
            .Select(file => (file.File, Hits: Scan(file.Code)))
            .Where(file => file.Hits.Count > 0)
            .ToDictionary(file => file.File, file => file.Hits, StringComparer.Ordinal);

    private const string BaselineFile = "PlatformBranchBaseline.txt";

    private static string BaselinePath() => Path.Combine(TestRepository.TestProject(), "ArchitectureTests", BaselineFile);

    private static Dictionary<string, int> ReadBaseline()
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var raw in File.ReadAllLines(BaselinePath()))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var bar = line.LastIndexOf('|');
            result[line[..bar]] = int.Parse(line[(bar + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        }
        return result;
    }

    [Fact]
    public void The_platform_branches_per_file_only_shrink()
    {
        var found = Measure();
        Assert.True(found.Count > 50, $"The scan saw platform branches in only {found.Count} files; it no longer reads src/.");
        var counts = found.ToDictionary(x => x.Key, x => x.Value.Count, StringComparer.Ordinal);
        var ratchet = ArchitectureSource.Compare(counts, ReadBaseline());
        var grownFiles = ratchet.Grown.Select(x => x[..x.IndexOf(": ", StringComparison.Ordinal)]).ToHashSet(StringComparer.Ordinal);
        ArchitectureSource.AssertNotGrown(ratchet, nameof(PlatformBranchArchitectureTests),
            "a new branch on a platform code (==, Equals, is, switch arm, case). Move the branch into PlatformProfile (a data field) or into the " +
            "platform's adapter, or raise the file's line in ArchitectureTests/PlatformBranchBaseline.txt with a reviewed `# why` above it; " +
            "the count per file may only shrink.",
            output, found.Where(x => grownFiles.Contains(x.Key)).SelectMany(x => x.Value.Select(hit => $"{x.Key}:{hit.Line} ({hit.Form})")));
        var all = found.Values.SelectMany(x => x).ToList();
        output.WriteLine($"Platform branches in src (outside adapters and PlatformProfile.cs): {all.Count} in {found.Count} files; " +
            string.Join(", ", all.GroupBy(hit => hit.Form).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}")) + ".");
    }

    [Fact]
    public void Baseline_is_rewritten_only_when_asked()
    {
        // The switch names this one file; GoldenUpdatePolicy refuses the rewrite on CI.
        var update = GoldenUpdatePolicy.Decide(BaselineFile, Environment.GetEnvironmentVariable("MARKETPLACEHUB_WRITE_PLATFORM_BRANCH_BASELINE") == "1" ? BaselineFile : null, null, Environment.GetEnvironmentVariable("CI"));
        Assert.True(update.Refusal is null, update.Refusal);
        if (!update.Rewrite) return;
        var current = Measure().ToDictionary(x => x.Key, x => x.Value.Count, StringComparer.Ordinal);
        var path = BaselinePath();
        var baseline = File.Exists(path) ? ReadBaseline() : null;
        if (baseline is not null && Environment.GetEnvironmentVariable("MARKETPLACEHUB_PLATFORM_BRANCH_ALLOW_RAISE") != "1")
        {
            var raised = current.Where(x => x.Value > baseline.GetValueOrDefault(x.Key)).Select(x => x.Key).ToList();
            Assert.True(raised.Count == 0, "The platform branch baseline only falls; these would rise or start, baseline not written:\n" + string.Join("\n", raised));
        }
        // Reasons written above a line are kept with it.
        var reasons = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (baseline is not null)
        {
            var pending = new List<string>();
            foreach (var raw in File.ReadAllLines(path).Skip(1))
            {
                var line = raw.Trim();
                if (line.StartsWith('#')) pending.Add(line);
                else if (line.Length > 0) { reasons[line[..line.LastIndexOf('|')]] = pending; pending = []; }
            }
        }
        var text = new StringBuilder("# Recorded platform branches per file (PlatformBranchArchitectureTests): file|count. The numbers only go down; see the test.\n");
        foreach (var (file, count) in current.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            foreach (var reason in reasons.GetValueOrDefault(file) ?? []) text.Append(reason).Append('\n');
            text.Append(file).Append('|').Append(count.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        }
        File.WriteAllText(path, text.ToString(), new UTF8Encoding(false));
    }

    // The scan sees the branches it is meant to see.
    [Fact]
    public void The_scan_finds_known_platform_branches()
    {
        var found = Measure();
        Assert.Contains(found["src/MarketplaceHub.Infrastructure/MarketplacePortRouter.cs"], hit => hit.Form == Form.SwitchArm);
        Assert.Contains(found["src/MarketplaceHub.Infrastructure/Persistence/MarketplaceConnectionService.cs"], hit => hit.Form == Form.Comparison);
        Assert.DoesNotContain(found.Keys, file => file.Contains("/Adapters/", StringComparison.Ordinal) || file.Contains("/tests/", StringComparison.Ordinal));
    }
}
