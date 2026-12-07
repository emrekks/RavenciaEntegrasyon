using System.Text;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// O7 (audit 6 Dec 2026, ARC-019): the source the architecture tests read, as code only. Comments become spaces; a plain
// string keeps its letters and digits (so "TRENDYOL" still reads as the platform code) and loses its punctuation; an
// interpolated or raw string and a char literal become spaces. Lengths and line breaks stay, so an index is a position
// in the original file. No Roslyn: the test project does not reference it, and these scans only need code vs. text.
internal static class ArchitectureSource
{
    public static IEnumerable<(string File, string Code)> Files(params string[] folders)
    {
        var root = TestRepository.Root();
        var separator = Path.DirectorySeparatorChar;
        return folders
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(root, folder), "*.cs", SearchOption.AllDirectories))
            .Where(file => !file.Contains($"{separator}obj{separator}", StringComparison.Ordinal) && !file.Contains($"{separator}bin{separator}", StringComparison.Ordinal)
                && !file.Contains($"{separator}Migrations{separator}", StringComparison.Ordinal) && !file.Contains($"{separator}MarketplaceHub.Web{separator}", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(file => (Path.GetRelativePath(root, file).Replace('\\', '/'), Code(File.ReadAllText(file))));
    }

    public static int LineOf(string code, int index) => code.AsSpan(0, index).Count('\n') + 1;

    // The command that shows every guard's findings (failures, baselines to lower, unresolved writes) on any branch.
    public const string Command = "dotnet test tests/MarketplaceHub.Application.Tests --filter \"FullyQualifiedName~.ArchitectureTests.\" --logger \"console;verbosity=detailed\"";

    public sealed record Ratchet(List<string> Grown, List<string> Shrunk);

    // The keys whose count went up (a failure) and those that went down (only printed: a branch that removes a use must
    // not break another branch's merge; whoever sees it lowers the baseline).
    public static Ratchet Compare(IReadOnlyDictionary<string, int> found, IReadOnlyDictionary<string, int> baseline) =>
        new(found.Where(x => x.Value > baseline.GetValueOrDefault(x.Key)).Select(x => $"{x.Key}: {x.Value} (baseline {baseline.GetValueOrDefault(x.Key)})").ToList(),
            baseline.Where(x => found.GetValueOrDefault(x.Key) < x.Value).Select(x => $"{x.Key}: {found.GetValueOrDefault(x.Key)} (baseline {x.Value})").ToList());

    // Fails on growth with the rule, prints a shrink as a baseline that can be lowered.
    public static void AssertNotGrown(Ratchet ratchet, string guard, string rule, Xunit.Abstractions.ITestOutputHelper output, IEnumerable<string>? details = null)
    {
        if (ratchet.Shrunk.Count > 0)
            output.WriteLine($"{guard}: fewer than the baseline (not a failure; lower the baseline in {guard}.cs):\n    " + string.Join("\n    ", ratchet.Shrunk));
        Xunit.Assert.True(ratchet.Grown.Count == 0, $"{guard}: {rule}\nNew (raise the baseline only with a reviewed reason):\n    {string.Join("\n    ", ratchet.Grown)}"
            + (details is null ? "" : "\nWhere:\n    " + string.Join("\n    ", details)) + $"\nAll guards: {Command}");
    }

    public static string Code(string source)
    {
        var output = new StringBuilder(source.Length);
        var index = 0;
        while (index < source.Length)
        {
            var c = source[index];
            var next = index + 1 < source.Length ? source[index + 1] : '\0';
            if (c == '/' && next == '/')
            {
                while (index < source.Length && source[index] != '\n') { output.Append(' '); index++; }
            }
            else if (c == '/' && next == '*')
            {
                var end = source.IndexOf("*/", index + 2, StringComparison.Ordinal);
                end = end < 0 ? source.Length : end + 2;
                Blank(source, index, end, output);
                index = end;
            }
            else if (c == '\'')
            {
                var end = index + 1;
                while (end < source.Length && source[end] != '\'' && source[end] != '\n') end += source[end] == '\\' ? 2 : 1;
                end = Math.Min(end + 1, source.Length);
                Blank(source, index, end, output);
                index = end;
            }
            else if (StringStart(source, index) is { } start)
            {
                var end = StringEnd(source, start);
                if (start.Plain)
                {
                    output.Append(source, index, start.ContentStart - index);
                    for (var at = start.ContentStart; at < end - 1; at++) output.Append(char.IsLetterOrDigit(source[at]) || source[at] == '_' ? source[at] : source[at] == '\n' ? '\n' : ' ');
                    output.Append('"');
                }
                else if (start.Interpolated && start.Quotes == 1)
                    Interpolated(source, index, start, end, output);
                else
                {
                    output.Append('"');
                    Blank(source, index + 1, end - 1, output);
                    output.Append('"');
                }
                index = end;
            }
            else
            {
                output.Append(c);
                index++;
            }
        }
        return output.ToString();
    }

    private sealed record StringOpening(int ContentStart, int Quotes, bool Verbatim, bool Interpolated, bool Plain);

    // A string literal starting here: "…", @"…", $"…", $@"…", @$"…", """…""" and $"""…""" (any number of $).
    private static StringOpening? StringStart(string source, int index)
    {
        if (index > 0 && (char.IsLetterOrDigit(source[index - 1]) || source[index - 1] is '_' or '$' or '@')) return null;
        var at = index;
        var dollars = 0;
        var verbatim = false;
        while (at < source.Length && (source[at] == '$' || source[at] == '@'))
        {
            if (source[at] == '$') dollars++; else verbatim = true;
            at++;
        }
        if (at >= source.Length || source[at] != '"') return null;
        var quotes = 0;
        while (at + quotes < source.Length && source[at + quotes] == '"') quotes++;
        // "" is an empty string, not a raw opening.
        if (quotes == 2) return new StringOpening(at + 1, 1, verbatim, dollars > 0, dollars == 0);
        if (quotes >= 3) return new StringOpening(at + quotes, quotes, false, dollars > 0, false);
        return new StringOpening(at + 1, 1, verbatim, dollars > 0, dollars == 0);
    }

    // The index just after the closing quote(s).
    private static int StringEnd(string source, StringOpening start)
    {
        var at = start.ContentStart;
        if (start.Quotes >= 3)
        {
            var closing = new string('"', start.Quotes);
            var end = source.IndexOf(closing, at, StringComparison.Ordinal);
            return end < 0 ? source.Length : end + start.Quotes;
        }
        var depth = 0;
        while (at < source.Length)
        {
            var c = source[at];
            if (start.Interpolated && c == '{')
            {
                if (at + 1 < source.Length && source[at + 1] == '{' && depth == 0) { at += 2; continue; }
                depth++;
            }
            else if (start.Interpolated && c == '}' && depth > 0) depth--;
            else if (depth > 0 && c is '"' or '$' or '@' && StringStart(source, at) is { } inner)
            {
                // A string inside an interpolation hole.
                at = StringEnd(source, inner);
                continue;
            }
            else if (depth > 0 && c == '\'')
            {
                at++;
                while (at < source.Length && source[at] != '\'' && source[at] != '\n') at += source[at] == '\\' ? 2 : 1;
            }
            else if (depth == 0 && !start.Verbatim && c == '\\') { at += 2; continue; }
            else if (depth == 0 && c == '"')
            {
                if (start.Verbatim && at + 1 < source.Length && source[at + 1] == '"') { at += 2; continue; }
                return at + 1;
            }
            else if (depth == 0 && !start.Verbatim && c == '\n') return at;
            at++;
        }
        return source.Length;
    }

    // An interpolated string: its text becomes spaces, each hole stays code in parentheses ({x} becomes (x)), so a
    // switch written inside a hole is still seen.
    private static void Interpolated(string source, int index, StringOpening start, int end, StringBuilder output)
    {
        output.Append('"');
        Blank(source, index + 1, start.ContentStart, output);
        var at = start.ContentStart;
        var close = end - 1;
        while (at < close)
        {
            if (source[at] == '{' && at + 1 < close && source[at + 1] == '{') { output.Append("  "); at += 2; continue; }
            if (source[at] != '{') { output.Append(source[at] == '\n' ? '\n' : ' '); at++; continue; }
            var holeEnd = HoleEnd(source, at, close);
            output.Append('(').Append(Code(source[(at + 1)..holeEnd])).Append(')');
            at = holeEnd + 1;
        }
        output.Append('"');
    }

    // The index of the brace that closes the interpolation hole opened at open.
    private static int HoleEnd(string source, int open, int limit)
    {
        var depth = 0;
        var at = open;
        while (at < limit)
        {
            var c = source[at];
            if (c is '"' or '$' or '@' && StringStart(source, at) is { } inner) { at = StringEnd(source, inner); continue; }
            if (c == '\'')
            {
                at++;
                while (at < limit && source[at] != '\'') at += source[at] == '\\' ? 2 : 1;
                at++;
                continue;
            }
            if (c == '{') depth++;
            else if (c == '}' && --depth == 0) return at;
            at++;
        }
        return Math.Max(open, limit - 1);
    }

    private static void Blank(string source, int from, int to, StringBuilder output)
    {
        for (var at = from; at < to; at++) output.Append(source[at] == '\n' ? '\n' : ' ');
    }

    // The index of the bracket that closes the one at open ((, [ or {), counting all three kinds.
    public static int Closing(string code, int open)
    {
        var depth = 0;
        for (var at = open; at < code.Length; at++)
        {
            if (code[at] is '(' or '[' or '{') depth++;
            else if (code[at] is ')' or ']' or '}' && --depth == 0) return at;
        }
        return code.Length;
    }

    // The text split at the given separator where it stands outside every bracket.
    public static List<string> SplitTopLevel(string text, char separator)
    {
        var parts = new List<string>();
        var depth = 0;
        var from = 0;
        for (var at = 0; at < text.Length; at++)
        {
            if (text[at] is '(' or '[' or '{') depth++;
            else if (text[at] is ')' or ']' or '}') depth--;
            else if (depth == 0 && text[at] == separator) { parts.Add(text[from..at]); from = at + 1; }
        }
        parts.Add(text[from..]);
        return parts;
    }

    // The index of the first top-level "=>" in the text, or -1.
    public static int TopLevelArrow(string text)
    {
        var depth = 0;
        for (var at = 0; at + 1 < text.Length; at++)
        {
            if (text[at] is '(' or '[' or '{') depth++;
            else if (text[at] is ')' or ']' or '}') depth--;
            else if (depth == 0 && text[at] == '=' && text[at + 1] == '>') return at;
        }
        return -1;
    }
}
