using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A ratchet on the size of the C# under src/: lines longer than 250 characters, methods over 400 lines and files over 1500
// lines may not grow and no new one may start; the numbers only go down. The debt that exists on 9 Dec 2026 is recorded in
// CodeSizeBaseline.txt (one entry per line, keyed by file / method, so two parallel branches that shrink different things
// merge without a conflict). A fix that lowers a number lowers its line too:
//   MARKETPLACEHUB_WRITE_SIZE_BASELINE=1 dotnet test tests/MarketplaceHub.Application.Tests --filter CodeSizeRatchetTests
// rewrites the file from the current tree and refuses to raise or add anything (MARKETPLACEHUB_SIZE_ALLOW_RAISE=1 is for a
// person who has decided to start a new measure). Migrations, obj, bin and generated files are not scanned. Line endings and
// path separators do not change a number: lines split on \n with a trailing \r dropped and paths are kept with '/'.
// Only code lines count (20 Dec 2026): a line counts when something outside a comment is on it, so comments and blank lines are
// free for every size and a comment line is never a long line (CodeSizeScan.CodeLines).
public sealed class CodeSizeRatchetTests(Xunit.Abstractions.ITestOutputHelper output)
{
    internal const int MaxLineLength = 250;
    internal const int MaxMethodLines = 400;
    internal const int MaxFileLines = 1500;

    private static readonly Lazy<CodeSizeScan.Result> Scan = new(() =>
    {
        var root = TestRepository.Root();
        var files = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Select(path => (Path: Path.GetRelativePath(root, path).Replace('\\', '/'), Full: path))
            .Where(file => CodeSizeScan.IsScanned(file.Path))
            .ToDictionary(file => file.Path, file => File.ReadAllText(file.Full), StringComparer.Ordinal);
        return CodeSizeScan.Measure(files);
    });

    private static string BaselinePath() => Path.Combine(TestRepository.TestProject(), "CodeSizeBaseline.txt");

    [Fact]
    public void Lines_over_250_characters_do_not_grow()
    {
        var scan = Scan.Value;
        Assert.True(scan.FileCount > 300, $"The scan saw only {scan.FileCount} files; it no longer finds src/.");
        Compare("long-lines", scan.LongLines);
    }

    [Fact]
    public void Methods_over_400_lines_do_not_grow_and_no_new_one_starts()
    {
        Compare("method", Scan.Value.Methods);
    }

    [Fact]
    public void Files_over_1500_lines_do_not_grow_and_no_new_one_starts()
    {
        Compare("file", Scan.Value.Files);
    }

    [Fact]
    public void Baseline_is_rewritten_only_when_asked()
    {
        if (Environment.GetEnvironmentVariable("MARKETPLACEHUB_WRITE_SIZE_BASELINE") != "1") return;
        var current = Scan.Value.Entries();
        var baseline = ReadBaseline();
        if (Environment.GetEnvironmentVariable("MARKETPLACEHUB_SIZE_ALLOW_RAISE") != "1")
        {
            var raised = current.Where(entry => !baseline.TryGetValue(entry.Key, out var was) || entry.Value > was).Select(entry => entry.Key).ToList();
            Assert.True(raised.Count == 0, "The size baseline only falls; these would rise or start, baseline not written:\n" + string.Join("\n", raised));
        }
        File.WriteAllText(BaselinePath(), CodeSizeScan.Format(current), new UTF8Encoding(false));
    }

    private void Compare(string kind, IReadOnlyDictionary<string, int> current)
    {
        var (failures, lowered) = Evaluate(kind, current, ReadBaseline());
        foreach (var line in lowered) output.WriteLine($"Fell, optionally lower it in CodeSizeBaseline.txt (never a failure): {line}");
        Assert.True(failures.Count == 0, $"{kind} size limits (line {MaxLineLength} characters, method {MaxMethodLines} lines, file {MaxFileLines} lines):\n" + string.Join("\n", failures));
    }

    // Only growth and a new violation fail; a number that fell (or an entry that is gone) is information, so a branch that
    // improves something never turns main red just because the baseline was not lowered with it.
    internal static (List<string> Failures, List<string> Lowered) Evaluate(string kind, IReadOnlyDictionary<string, int> current, IReadOnlyDictionary<string, int> allBaseline)
    {
        var baseline = allBaseline.Where(entry => entry.Key.StartsWith(kind + "|", StringComparison.Ordinal))
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        var failures = new List<string>();
        var lowered = new List<string>();
        foreach (var (name, value) in current.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            var key = $"{kind}|{name}";
            if (!baseline.TryGetValue(key, out var was)) failures.Add($"{key}: new, {value} (split it instead of adding it to CodeSizeBaseline.txt)");
            else if (value > was) failures.Add($"{key}: grew from {was} to {value}");
            else if (value < was) lowered.Add($"{key}: {was} -> {value}");
        }
        lowered.AddRange(baseline.Where(entry => !current.ContainsKey(entry.Key[(kind.Length + 1)..])).Select(entry => $"{entry.Key}: {entry.Value} -> under the limit"));
        return (failures, lowered);
    }

    [Fact]
    public void A_fall_passes_while_growth_and_a_new_violation_fail()
    {
        var baseline = new Dictionary<string, int> { ["method|a.cs|M"] = 500, ["method|b.cs|N"] = 450, ["file|a.cs"] = 1600 };
        var fell = Evaluate("method", new Dictionary<string, int> { ["a.cs|M"] = 450 }, baseline);
        Assert.Empty(fell.Failures);
        Assert.Equal(2, fell.Lowered.Count);
        var grew = Evaluate("method", new Dictionary<string, int> { ["a.cs|M"] = 501, ["b.cs|N"] = 450, ["c.cs|X"] = 401 }, baseline);
        Assert.Equal(2, grew.Failures.Count);
        Assert.Empty(grew.Lowered);
    }

    private static Dictionary<string, int> ReadBaseline()
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var raw in File.ReadAllLines(BaselinePath()))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var cut = line.LastIndexOf('|');
            result[line[..cut]] = int.Parse(line[(cut + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        }
        return result;
    }

    // The scanner itself, tested on small sources.
    [Fact]
    public void Scanner_counts_long_lines_and_file_lines_the_same_for_LF_and_CRLF()
    {
        var text = new string('x', MaxLineLength) + "\n" + new string('x', MaxLineLength + 1) + "\r\nshort\r\n";
        foreach (var variant in new[] { text, text.Replace("\r\n", "\n"), text.Replace("\n", "\r\n").Replace("\r\r\n", "\r\n") })
        {
            Assert.Equal(1, CodeSizeScan.LongLineCount(variant));
            Assert.Equal(3, CodeSizeScan.CodeLineCount(variant));
        }
    }

    [Fact]
    public void Scanner_counts_only_code_lines_comments_and_blank_lines_are_free()
    {
        var longComment = "    // " + new string('c', MaxLineLength);
        var source = "using System;\n\n/// <summary>Docs.</summary>\nclass C\n{\n    void M()\n    {\n" + longComment + "\n        /* a\n           block */\n\n"
            + "        var url = \"https://x\"; // trailing\n        var raw = \"\"\"\n            // inside a raw string\n            \"\"\";\n    }\n}\n";
        // Code: using, class, {, void M(), {, var url, var raw (3 lines), }, }.
        Assert.Equal(11, CodeSizeScan.CodeLineCount(source));
        Assert.Equal(0, CodeSizeScan.LongLineCount(source));
        Assert.Equal(7, CodeSizeScan.Methods(source, minimumLines: 1)["M"]);
        Assert.Equal(1, CodeSizeScan.LongLineCount("var a = 1; // " + new string('c', MaxLineLength)));
    }

    [Fact]
    public void Scanner_finds_methods_constructors_and_local_functions_but_not_control_flow_or_lambdas()
    {
        var source = """
            namespace N;
            public sealed class C(int primary)
            {
                [Fact]
                public async Task<int> Big<T>(
                    int a,
                    string b = "{")
                {
                    if (a > 0)
                    {
                        a++;
                    }
                    foreach (var x in new[] { 1 }) { a += x; }
                    Run(() =>
                    {
                        a++;
                        Other(a);
                    });
                    var o = new Thing(a) { Value = 1 };
                    int Local(int z)
                    {
                        return z;
                    }
                    try { a++; } catch (Exception) { a--; }
                    return a;
                }
                public C() : this(1)
                {
                }
                public int Expression() => 1;
                public int Prop { get { return 1; } }
            }
            """;
        var methods = CodeSizeScan.Methods(source, minimumLines: 1);
        Assert.Equal(["Big", "C", "Local"], methods.Keys.OrderBy(key => key, StringComparer.Ordinal));
        Assert.Equal(23, methods["Big"]);
        Assert.Equal(3, methods["C"]);
        Assert.Equal(4, methods["Local"]);
    }

    [Fact]
    public void Scanner_ignores_braces_in_strings_comments_and_raw_strings()
    {
        var source = "class C\n{\n    void M()\n    {\n        var a = \"}\"; // }\n        var b = $\"{(a == \"x\" ? \"}\" : \"{\")}\";\n        var c = @\"}\n}\";\n        var d = \"\"\"\n            } }\n            \"\"\";\n        /* } */\n        var e = '}';\n    }\n    void N()\n    {\n    }\n}\n";
        var methods = CodeSizeScan.Methods(source, minimumLines: 1);
        Assert.Equal(["M", "N"], methods.Keys.OrderBy(key => key, StringComparer.Ordinal));
        // 12 lines, the comment line "/* } */" is not code.
        Assert.Equal(11, methods["M"]);
        Assert.Equal(3, methods["N"]);
    }

    [Fact]
    public void Scanner_keeps_the_longer_of_two_overloads_and_applies_the_minimum()
    {
        var body = string.Concat(Enumerable.Repeat("        x++;\n", 8));
        var source = "class C\n{\n    void M()\n    {\n    }\n    void M(int x)\n    {\n" + body + "    }\n}\n";
        Assert.Equal(11, CodeSizeScan.Methods(source, minimumLines: 5)["M"]);
        Assert.Empty(CodeSizeScan.Methods(source, minimumLines: 12));
    }

    [Theory]
    [InlineData("src/MarketplaceHub.Infrastructure/Persistence/Migrations/20260101_X.cs", false)]
    [InlineData("src/MarketplaceHub.Api/obj/Debug/x.cs", false)]
    [InlineData("src/MarketplaceHub.Api/Foo.g.cs", false)]
    [InlineData("src/MarketplaceHub.Api/Foo.Designer.cs", false)]
    [InlineData("src/MarketplaceHub.Api/Program.cs", true)]
    public void Scanner_skips_migrations_and_generated_files(string path, bool scanned)
    {
        Assert.Equal(scanned, CodeSizeScan.IsScanned(path));
    }
}

internal static partial class CodeSizeScan
{
    internal sealed record Result(int FileCount, SortedDictionary<string, int> LongLines, SortedDictionary<string, int> Methods, SortedDictionary<string, int> Files)
    {
        // Every recorded entry, key = "kind|name".
        public SortedDictionary<string, int> Entries()
        {
            var all = new SortedDictionary<string, int>(StringComparer.Ordinal);
            foreach (var (key, value) in LongLines) all[$"long-lines|{key}"] = value;
            foreach (var (key, value) in Methods) all[$"method|{key}"] = value;
            foreach (var (key, value) in Files) all[$"file|{key}"] = value;
            return all;
        }
    }

    public static bool IsScanned(string path) =>
        !path.Contains("/Migrations/", StringComparison.Ordinal) && !path.Contains("/obj/", StringComparison.Ordinal) && !path.Contains("/bin/", StringComparison.Ordinal)
        && !path.EndsWith(".g.cs", StringComparison.Ordinal) && !path.EndsWith(".Designer.cs", StringComparison.Ordinal) && !path.EndsWith(".generated.cs", StringComparison.Ordinal);

    private static string[] Split(string text) => text.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();

    /// <summary>For each line (index 0 = line 1), whether it holds code: a character outside every comment that is not white space.
    /// Strings, raw strings and characters are code, so "//" in one is never taken for a comment.</summary>
    public static bool[] CodeLines(string text)
    {
        var masked = Mask(text, blankStrings: false);
        var lines = Split(new string(masked));
        if (lines.Length > 0 && lines[^1].Length == 0) lines = lines[..^1];
        return lines.Select(line => !string.IsNullOrWhiteSpace(line)).ToArray();
    }

    public static int CodeLineCount(string text) => CodeLines(text).Count(code => code);

    // The code lines from line 'first' to line 'last' (1-based, inclusive).
    private static int CodeLinesBetween(bool[] code, int first, int last)
    {
        var count = 0;
        for (var line = Math.Max(first, 1); line <= last && line <= code.Length; line++) if (code[line - 1]) count++;
        return count;
    }

    public static int LongLineCount(string text)
    {
        var code = CodeLines(text);
        return Split(text).Where((line, index) => index < code.Length && code[index]).Count(line => line.Length > CodeSizeRatchetTests.MaxLineLength);
    }

    public static Result Measure(IReadOnlyDictionary<string, string> sources)
    {
        var longLines = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var methods = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var files = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var (path, text) in sources)
        {
            if (text.AsSpan(0, Math.Min(text.Length, 300)).Contains("<auto-generated", StringComparison.Ordinal)) continue;
            var count = LongLineCount(text);
            if (count > 0) longLines[path] = count;
            var lines = CodeLineCount(text);
            if (lines > CodeSizeRatchetTests.MaxFileLines) files[path] = lines;
            foreach (var (name, size) in Methods(text, CodeSizeRatchetTests.MaxMethodLines + 1)) methods[$"{path}|{name}"] = size;
        }
        return new(sources.Count, longLines, methods, files);
    }

    public static string Format(SortedDictionary<string, int> entries)
    {
        var builder = new StringBuilder("# Recorded debt of CodeSizeRatchetTests: kind|file[|method]|size. The numbers only go down; see the test for how to lower them.\n");
        foreach (var (key, value) in entries) builder.Append(key).Append('|').Append(value).Append('\n');
        return builder.ToString();
    }

    private static readonly HashSet<string> NotMethods = new(StringComparer.Ordinal)
    {
        "if", "else", "for", "foreach", "while", "do", "switch", "using", "lock", "catch", "fixed", "return", "throw", "await", "yield", "new",
        "typeof", "sizeof", "checked", "unchecked", "nameof", "when", "delegate", "try", "finally", "case", "default", "unsafe", "get", "set", "init", "add", "remove",
    };

    [GeneratedRegex(@"\b(class|record|struct|interface|enum|namespace)\b")]
    private static partial Regex TypeKeyword();

    [GeneratedRegex(@"([A-Za-z_][A-Za-z0-9_]*)\s*(<[^<>()=]*>)?\s*$")]
    private static partial Regex TrailingName();

    /// <summary>The methods, constructors and local functions with a block body of at least <paramref name="minimumLines"/> code lines, name -> code lines (the longer of equal names).</summary>
    public static SortedDictionary<string, int> Methods(string text, int minimumLines)
    {
        var code = Mask(text);
        var codeLines = CodeLines(text);
        var result = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var lineOf = new int[code.Length + 1];
        for (int i = 0, line = 1; i < code.Length; i++) { lineOf[i] = line; if (code[i] == '\n') line++; lineOf[i + 1] = line; }
        var frames = new Stack<(string? Name, int StartLine, int ParenDepth)>();
        var parenDepth = 0;
        var headerStart = 0;
        for (var i = 0; i < code.Length; i++)
        {
            switch (code[i])
            {
                case '(': parenDepth++; break;
                case ')': parenDepth--; break;
                case ';' when parenDepth <= 0: headerStart = i + 1; break;
                case '{':
                    {
                        var header = code.AsSpan(headerStart, i - headerStart).ToString();
                        var first = headerStart;
                        while (first < i && char.IsWhiteSpace(code[first])) first++;
                        frames.Push((MethodName(header), lineOf[first], parenDepth));
                        parenDepth = 0;
                        headerStart = i + 1;
                        break;
                    }
                case '}':
                    {
                        if (frames.Count == 0) break;
                        var (name, startLine, outer) = frames.Pop();
                        parenDepth = outer;
                        if (name is not null)
                        {
                            var size = CodeLinesBetween(codeLines, startLine, lineOf[i]);
                            if (size >= minimumLines && (!result.TryGetValue(name, out var was) || size > was)) result[name] = size;
                        }
                        headerStart = i + 1;
                        break;
                    }
            }
        }
        return result;
    }

    private static string? MethodName(string header)
    {
        var h = header.Trim();
        // Leading attributes: balanced [...] groups.
        while (h.StartsWith('['))
        {
            var depth = 0;
            var end = -1;
            for (var i = 0; i < h.Length && end < 0; i++)
            {
                if (h[i] == '[') depth++;
                else if (h[i] == ']' && --depth == 0) end = i;
            }
            if (end < 0) return null;
            h = h[(end + 1)..].TrimStart();
        }
        if (h.Length == 0 || h.EndsWith("=>", StringComparison.Ordinal)) return null;
        var paren = h.IndexOf('(');
        if (paren <= 0) return null;
        var prefix = h[..paren];
        if (prefix.Contains('=') || TypeKeyword().IsMatch(prefix)) return null;
        var firstWord = Regex.Match(h, @"^[A-Za-z_][A-Za-z0-9_]*").Value;
        if (NotMethods.Contains(firstWord)) return null;
        var match = TrailingName().Match(prefix);
        return match.Success && !NotMethods.Contains(match.Groups[1].Value) ? match.Groups[1].Value : null;
    }

    /// <summary>The text with every comment blanked out, and every string and character literal too unless <paramref name="blankStrings"/> is
    /// false (newlines kept), so braces in them do not count.</summary>
    private static char[] Mask(string text, bool blankStrings = true)
    {
        var output = text.ToCharArray();
        var i = 0;
        void Blank(int from, int to)
        {
            for (var k = from; k < to && k < output.Length; k++) if (output[k] != '\n') output[k] = ' ';
        }
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                var end = text.IndexOf('\n', i);
                if (end < 0) end = text.Length;
                Blank(i, end);
                i = end;
            }
            else if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? text.Length : end + 2;
                Blank(i, end);
                i = end;
            }
            else if (c == '\'')
            {
                var end = i + 1;
                while (end < text.Length && text[end] != '\'' && text[end] != '\n') end += text[end] == '\\' ? 2 : 1;
                end = Math.Min(end + 1, text.Length);
                if (blankStrings) Blank(i, end);
                i = end;
            }
            else if (c == '"')
            {
                var interpolated = false;
                var verbatim = false;
                for (var back = i - 1; back >= 0 && (text[back] == '$' || text[back] == '@'); back--)
                {
                    if (text[back] == '$') interpolated = true; else verbatim = true;
                }
                var end = StringEnd(text, i, interpolated, verbatim);
                if (blankStrings) Blank(i, end);
                i = end;
            }
            else i++;
        }
        return output;
    }

    // The index after the string literal that opens with the quote at 'start'.
    private static int StringEnd(string text, int start, bool interpolated, bool verbatim)
    {
        var quotes = 0;
        while (start + quotes < text.Length && text[start + quotes] == '"') quotes++;
        if (quotes >= 3)
        {
            // Raw string: ends at a run of at least as many quotes.
            var close = new string('"', quotes);
            var end = text.IndexOf(close, start + quotes, StringComparison.Ordinal);
            if (end < 0) return text.Length;
            end += quotes;
            while (end < text.Length && text[end] == '"') end++;
            return end;
        }
        var i = start + 1;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '"')
            {
                if (verbatim && i + 1 < text.Length && text[i + 1] == '"') { i += 2; continue; }
                return i + 1;
            }
            if (c == '\\' && !verbatim) { i += 2; continue; }
            if (c == '\n' && !verbatim && !interpolated) return i + 1;
            if (interpolated && c == '{')
            {
                if (i + 1 < text.Length && text[i + 1] == '{') { i += 2; continue; }
                i = HoleEnd(text, i + 1);
                continue;
            }
            i++;
        }
        return text.Length;
    }

    // The index after the interpolation hole whose content starts at 'start' (nested strings and braces handled).
    private static int HoleEnd(string text, int start)
    {
        var depth = 1;
        var i = start;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '"')
            {
                var interpolated = false;
                var verbatim = false;
                for (var back = i - 1; back >= start && (text[back] == '$' || text[back] == '@'); back--)
                {
                    if (text[back] == '$') interpolated = true; else verbatim = true;
                }
                i = StringEnd(text, i, interpolated, verbatim);
                continue;
            }
            if (c == '\'') { i += text[i + 1] == '\\' ? 4 : 3; continue; }
            if (c == '{') depth++;
            else if (c == '}' && --depth == 0) return i + 1;
            i++;
        }
        return text.Length;
    }
}
