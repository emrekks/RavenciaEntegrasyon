using System.Text;
using MarketplaceHub.Application.Tests.Contracts;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The size ratchet of the C# under src/: one lock with one baseline, CodeSizeBaseline.txt (20 Dec 2026). It used to be four
// (CodeSizeRatchetTests: long lines, methods over 400, files over 1500; CodeSizeTierRatchetTests: methods of 200+, files over 800;
// ClassSizeRatchetTests: classes over 800 over all their partial files; PartialClassRatchetTests: five named classes), so one growth
// failed two of them, each with its own baseline to touch. What it holds, in code lines (CodeSizeScan.CodeLines: comments and blank
// lines are free):
//   long-lines|file            code lines longer than 250 characters
//   method|file|method         methods, constructors and local functions of 200 code lines or more (a second one of the same
//                              name in the file is "name (2)", so it does not hide behind the longer one)
//   class|project|type         a class, record, struct or interface over 800 code lines, summed over all its partial files
//   class-files|project|type   how many files hold a part of such a type: a class is split into real classes, not into more
//                              partial files that each stay small (ProductJobService reached 3,376 lines that way)
//   file|file                  a file over 800 code lines
// A recorded number may only fall and no new entry may start, so a new file, method or class stays under its limit. One growth is
// reported once: a file's line is left out when a large class with a part in that file grew too (the class line names it).
// A change that shrinks or removes an entry may lower its line:
//   MARKETPLACEHUB_WRITE_SIZE_BASELINE=1 dotnet test tests/MarketplaceHub.Application.Tests --filter CodeSizeRatchetTests
// rewrites the file from the current tree and refuses to raise or add anything (MARKETPLACEHUB_SIZE_ALLOW_RAISE=1 is for a person
// who has decided to record new debt). Migrations, obj, bin and generated files are not scanned (CodeSizeScan.IsScanned); line
// endings and path separators do not change a number.
public sealed class CodeSizeRatchetTests(Xunit.Abstractions.ITestOutputHelper output)
{
    internal const int MaxLineLength = 250;
    /// <summary>A method of this many code lines or more is debt.</summary>
    internal const int MaxMethodLines = 200;
    /// <summary>A type over this many code lines (over all its partial files) is debt.</summary>
    internal const int MaxClassLines = 800;
    /// <summary>A file over this many code lines is debt.</summary>
    internal const int MaxFileLines = 800;

    private static readonly Lazy<CodeSizeScan.Result> Scan = new(() =>
    {
        var root = TestRepository.Root();
        var files = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Select(path => (Path: Path.GetRelativePath(root, path).Replace('\\', '/'), Full: path))
            .Where(file => CodeSizeScan.IsScanned(file.Path))
            .ToDictionary(file => file.Path, file => File.ReadAllText(file.Full), StringComparer.Ordinal);
        return CodeSizeScan.Measure(files);
    });

    private const string BaselineFile = "CodeSizeBaseline.txt";

    private static string BaselinePath() => Path.Combine(TestRepository.TestProject(), BaselineFile);

    [Fact]
    public void Code_size_debt_only_shrinks_and_no_new_debt_starts()
    {
        var scan = Scan.Value;
        Assert.True(scan.FileCount > 300, $"The scan saw only {scan.FileCount} files; it no longer finds src/.");
        // The scanner must keep seeing the types: if it stopped recognising declarations, every class would look small.
        Assert.True(scan.TypeCount > 500, $"The scan saw only {scan.TypeCount} types in {scan.FileCount} files; it no longer recognises declarations.");
        Assert.True(scan.TypeLines * 10 >= scan.TotalLines * 8, $"Only {scan.TypeLines} of {scan.TotalLines} code lines lie inside a type the scan recognised; it misses declarations.");
        var (failures, lowered) = Evaluate(scan.Entries, ReadBaseline(), scan.ClassesInFile, scan.Places);
        foreach (var line in lowered) output.WriteLine($"Fell, optionally lower it in CodeSizeBaseline.txt (never a failure): {line}");
        Assert.True(failures.Count == 0, $"C# size (code lines; line {MaxLineLength} characters, method under {MaxMethodLines}, class and file "
            + $"{MaxClassLines}; CodeSizeBaseline.txt is never raised to make room):\n" + string.Join("\n", failures));
    }

    [Fact]
    public void Baseline_is_rewritten_only_when_asked()
    {
        // The switch names this one file; GoldenUpdatePolicy refuses the rewrite on CI.
        var update = GoldenUpdatePolicy.Decide(BaselineFile, Environment.GetEnvironmentVariable("MARKETPLACEHUB_WRITE_SIZE_BASELINE") == "1" ? BaselineFile : null, null, Environment.GetEnvironmentVariable("CI"));
        Assert.True(update.Refusal is null, update.Refusal);
        if (!update.Rewrite) return;
        var current = Scan.Value.Entries;
        var baseline = ReadBaseline();
        if (Environment.GetEnvironmentVariable("MARKETPLACEHUB_SIZE_ALLOW_RAISE") != "1")
        {
            var raised = current.Where(entry => !baseline.TryGetValue(entry.Key, out var was) || entry.Value > was).Select(entry => entry.Key).ToList();
            Assert.True(raised.Count == 0, "CodeSizeBaseline.txt only falls; these would rise or start, baseline not written:\n" + string.Join("\n", raised));
        }
        File.WriteAllText(BaselinePath(), Format(current), new UTF8Encoding(false));
    }

    // The one method of 200+ code lines kept on purpose: the baseline carries why, and a rewrite keeps the note.
    private const string TryLeaseException =
        "# Accepted exception (19 Dec 2026, ARC-005/COD-005): method|...JobLeaseService.cs|TryLeaseAsync stays. Most of its lines are one\n"
        + "# interpolated SQL statement (the lease query: WITH busy ... FOR UPDATE OF job SKIP LOCKED); the C# around it is about 105 lines. Cutting the\n"
        + "# statement into pieces would only scatter one query; the entry may still only fall.\n";

    internal static string Format(SortedDictionary<string, int> entries)
    {
        var builder = new StringBuilder("# Recorded debt of CodeSizeRatchetTests, in code lines: long-lines|file|n, method|file|method|lines (200 or more),\n")
            .Append("# class|project|namespace.type|lines and class-files|project|namespace.type|files (a type over 800 lines over all its partial files),\n")
            .Append("# file|file|lines (over 800). The numbers only go down; see the test for how to lower them.\n")
            .Append(TryLeaseException);
        foreach (var (key, value) in entries) builder.Append(key).Append('|').Append(value.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        return builder.ToString();
    }

    private static Dictionary<string, int> ReadBaseline() => ParseBaseline(File.ReadAllLines(BaselinePath()));

    internal static Dictionary<string, int> ParseBaseline(IEnumerable<string> rows)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var raw in rows)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var cut = line.LastIndexOf('|');
            Assert.True(cut > 0, $"CodeSizeBaseline.txt: expected kind|name|number, found: {line}");
            Assert.False(result.ContainsKey(line[..cut]), $"CodeSizeBaseline.txt: {line[..cut]} is listed twice.");
            result[line[..cut]] = int.Parse(line[(cut + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        }
        return result;
    }

    private static string Kind(string key) => key[..key.IndexOf('|', StringComparison.Ordinal)];

    // What to do about it, with how much has to go: "over" is the growth, or what a new entry holds past its limit.
    private static string Remedy(string kind, int over) => kind switch
    {
        CodeSizeScan.LongLinesKind => $"break {over} of these lines so that each part has at most {MaxLineLength} characters",
        CodeSizeScan.MethodKind => $"take {over} code lines out: move a block into a method of its own, or shorten or remove lines",
        CodeSizeScan.ClassKind => $"take {over} code lines out: move a method into another class (a helper, a policy), or shorten or remove lines; another partial file does not make it smaller",
        CodeSizeScan.ClassFilesKind => $"put the code of {over} of these files into the others or into a class of its own; a class is split into real classes, not into more partial files",
        _ => $"take {over} code lines out: move a type into a file of its own, or shorten or remove lines",
    };

    private static int Limit(string kind) => kind switch
    {
        CodeSizeScan.LongLinesKind => 0,
        CodeSizeScan.MethodKind => MaxMethodLines - 1,
        CodeSizeScan.ClassKind => MaxClassLines,
        CodeSizeScan.ClassFilesKind => 1,
        _ => MaxFileLines,
    };

    private static string Unit(string kind) => kind switch
    {
        CodeSizeScan.LongLinesKind => "long lines",
        CodeSizeScan.ClassFilesKind => "files",
        _ => "code lines",
    };

    // Growth and a new entry fail; a fall (or an entry that is gone) is information, so a branch that improves something never turns
    // main red because the baseline was not lowered with it. A file's growth is not listed when a large class with a part in that
    // file grew or started too: the same lines would fail twice.
    internal static (List<string> Failures, List<string> Lowered) Evaluate(IReadOnlyDictionary<string, int> current, IReadOnlyDictionary<string, int> baseline,
        IReadOnlyDictionary<string, string[]> classesInFile, IReadOnlyDictionary<string, string>? places = null)
    {
        var failed = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var lowered = new List<string>();
        foreach (var (key, now) in current.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            var kind = Kind(key);
            var place = places?.GetValueOrDefault(key) is { } where ? $"\n    where: {where}" : "";
            if (!baseline.TryGetValue(key, out var was)) failed[key] = $"{key}: new, {now} {Unit(kind)} ({Remedy(kind, now - Limit(kind))}){place}";
            else if (now > was) failed[key] = $"{key}: grew from {was} to {now} {Unit(kind)} ({Remedy(kind, now - was)}){place}";
            else if (now < was) lowered.Add($"{key}: {was} -> {now}");
        }
        lowered.AddRange(baseline.Where(entry => !current.ContainsKey(entry.Key)).OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => $"{entry.Key}: {entry.Value} -> under the limit"));
        var failures = failed.Where(entry => !(Kind(entry.Key) == CodeSizeScan.FileKind
                && classesInFile.TryGetValue(entry.Key[(CodeSizeScan.FileKind.Length + 1)..], out var classes) && classes.Any(failed.ContainsKey)))
            .Select(entry => entry.Value).ToList();
        return (failures, lowered);
    }

    private static readonly Dictionary<string, string[]> NoClasses = new(StringComparer.Ordinal);

    [Fact]
    public void A_fall_passes_while_growth_and_new_debt_fail()
    {
        var baseline = new Dictionary<string, int>
        {
            ["long-lines|a.cs"] = 3,
            ["method|a.cs|M"] = 250,
            ["method|b.cs|N"] = 210,
            ["file|a.cs"] = 900,
            ["class|P|N.A"] = 3000,
            ["class-files|P|N.A"] = 3,
            ["class|P|N.Gone"] = 850,
            ["class-files|P|N.Gone"] = 1,
        };
        var fell = Evaluate(new Dictionary<string, int> { ["long-lines|a.cs"] = 2, ["method|a.cs|M"] = 240, ["file|a.cs"] = 900, ["class|P|N.A"] = 2900, ["class-files|P|N.A"] = 2 },
            baseline, NoClasses);
        Assert.Empty(fell.Failures);
        Assert.Equal(["class-files|P|N.A: 3 -> 2", "class|P|N.A: 3000 -> 2900", "long-lines|a.cs: 3 -> 2", "method|a.cs|M: 250 -> 240",
            "class-files|P|N.Gone: 1 -> under the limit", "class|P|N.Gone: 850 -> under the limit", "method|b.cs|N: 210 -> under the limit"], fell.Lowered);

        var grew = Evaluate(new Dictionary<string, int>
        {
            ["long-lines|a.cs"] = 4,
            ["long-lines|c.cs"] = 1,
            ["method|a.cs|M"] = 251,
            ["method|c.cs|X"] = 200,
            ["file|a.cs"] = 901,
            ["file|b.cs"] = 801,
            ["class|P|N.A"] = 3005,
            ["class-files|P|N.A"] = 4,
            ["class|P|N.C"] = 801,
            ["class-files|P|N.C"] = 4,
            ["class|Q|N.A"] = 801,
        }, baseline, NoClasses);
        Assert.Equal([
            "class-files|P|N.A: grew from 3 to 4 files (put the code of 1 of these files into the others or into a class of its own; a class is split into real classes, not into more partial files)",
            "class-files|P|N.C: new, 4 files (put the code of 3 of these files into the others or into a class of its own; a class is split into real classes, not into more partial files)",
            "class|P|N.A: grew from 3000 to 3005 code lines (take 5 code lines out: move a method into another class (a helper, a policy), or shorten or remove lines; another partial file does not make it smaller)",
            "class|P|N.C: new, 801 code lines (take 1 code lines out: move a method into another class (a helper, a policy), or shorten or remove lines; another partial file does not make it smaller)",
            // The same name in another project is another class.
            "class|Q|N.A: new, 801 code lines (take 1 code lines out: move a method into another class (a helper, a policy), or shorten or remove lines; another partial file does not make it smaller)",
            "file|a.cs: grew from 900 to 901 code lines (take 1 code lines out: move a type into a file of its own, or shorten or remove lines)",
            "file|b.cs: new, 801 code lines (take 1 code lines out: move a type into a file of its own, or shorten or remove lines)",
            "long-lines|a.cs: grew from 3 to 4 long lines (break 1 of these lines so that each part has at most 250 characters)",
            "long-lines|c.cs: new, 1 long lines (break 1 of these lines so that each part has at most 250 characters)",
            "method|a.cs|M: grew from 250 to 251 code lines (take 1 code lines out: move a block into a method of its own, or shorten or remove lines)",
            "method|c.cs|X: new, 200 code lines (take 1 code lines out: move a block into a method of its own, or shorten or remove lines)"], grew.Failures);
    }

    [Fact]
    public void One_growth_is_reported_once_but_a_file_that_grew_beside_its_class_still_fails()
    {
        var baseline = new Dictionary<string, int> { ["file|a.cs"] = 900, ["class|P|N.A"] = 880, ["class-files|P|N.A"] = 1 };
        var inFile = new Dictionary<string, string[]>(StringComparer.Ordinal) { ["a.cs"] = ["class|P|N.A"] };
        // Two lines added to the class: its file grew by the same two lines, reported once (19 Dec 2026, run 50470404015: twice).
        var both = Evaluate(new Dictionary<string, int> { ["file|a.cs"] = 902, ["class|P|N.A"] = 882, ["class-files|P|N.A"] = 1 }, baseline, inFile);
        Assert.Equal(["class|P|N.A: grew from 880 to 882 code lines (take 2 code lines out: move a method into another class (a helper, a policy), or shorten or remove lines; another partial file does not make it smaller)"], both.Failures);
        // A new small type in the same file: the class did not grow, the file did.
        var beside = Evaluate(new Dictionary<string, int> { ["file|a.cs"] = 930, ["class|P|N.A"] = 880, ["class-files|P|N.A"] = 1 }, baseline, inFile);
        Assert.Equal(["file|a.cs: grew from 900 to 930 code lines (take 30 code lines out: move a type into a file of its own, or shorten or remove lines)"], beside.Failures);
    }

    // The faults the four old locks were made for, measured from source and judged by this one lock.
    [Fact]
    public void The_old_locks_faults_are_still_caught_from_source()
    {
        static string Lines(int count, string indent = "        ") => string.Concat(Enumerable.Range(0, count).Select(index => $"{indent}x{index}++;\n"));
        static string Class(string name, int bodyLines, string modifiers = "public sealed partial class") =>
            $"namespace App;\n{modifiers} {name}\n{{\n    void {name}Part{bodyLines}()\n    {{\n{Lines(bodyLines)}    }}\n}}\n";
        var empty = new Dictionary<string, int>();

        // ClassSize: a class grows through a new partial file that stays small (each part under 800 code lines, together over it;
        // a part is its body plus six lines of declaration and braces).
        var spread = CodeSizeScan.Measure(new Dictionary<string, string>
        {
            ["src/P/Job.cs"] = Class("Job", 150),
            ["src/P/Job.Part1.cs"] = Class("Job", 400),
            ["src/P/Job.Part2.cs"] = Class("Job", 400),
        });
        Assert.Equal(968, spread.Entries["class|P|App.Job"]);
        Assert.Equal(3, spread.Entries["class-files|P|App.Job"]);
        Assert.DoesNotContain(spread.Entries.Keys, key => key.StartsWith("file|", StringComparison.Ordinal));
        var recorded = new Dictionary<string, int>(spread.Entries.Where(entry => entry.Key.StartsWith("class", StringComparison.Ordinal)), StringComparer.Ordinal);
        recorded["class-files|P|App.Job"] = 2;
        Assert.Contains(Evaluate(spread.Entries, recorded, spread.ClassesInFile).Failures, failure => failure.StartsWith("class-files|P|App.Job: grew from 2 to 3", StringComparison.Ordinal));

        // CodeSizeTier: a new file over 800 code lines of small types, and a new method of 200 code lines.
        var types = string.Concat(Enumerable.Range(0, 9).Select(index => $"public sealed class T{index}\n{{\n    void M()\n    {{\n{Lines(90)}    }}\n}}\n"));
        var wide = CodeSizeScan.Measure(new Dictionary<string, string> { ["src/P/Models.cs"] = "namespace App;\n" + types, ["src/P/Long.cs"] = Class("Long", 197) });
        Assert.Equal(["file|src/P/Models.cs", "method|src/P/Long.cs|LongPart197"], Evaluate(wide.Entries, empty, wide.ClassesInFile).Failures.Select(failure => failure[..failure.IndexOf(':', StringComparison.Ordinal)]));

        // CodeSize: a new code line over 250 characters; a long comment line is free.
        var longLine = CodeSizeScan.Measure(new Dictionary<string, string>
        {
            ["src/P/A.cs"] = $"namespace App;\nclass A\n{{\n    string s = \"{new string('x', MaxLineLength)}\";\n}}\n",
            ["src/P/B.cs"] = $"namespace App;\n// {new string('x', MaxLineLength)}\nclass B\n{{\n}}\n",
        });
        Assert.Equal(["long-lines|src/P/A.cs: new, 1 long lines (break 1 of these lines so that each part has at most 250 characters)"], Evaluate(longLine.Entries, empty, longLine.ClassesInFile).Failures);

        // A class in one file over 800 lines that gains a line: its file's growth is not listed again, only the class (and the method
        // the line went into, a measure of its own); the old locks failed CodeSizeTier and ClassSize for it.
        var single = new Dictionary<string, string> { ["src/P/Big.cs"] = Class("Big", 805) };
        var before = CodeSizeScan.Measure(single);
        Assert.Equal(["class-files|P|App.Big", "class|P|App.Big", "file|src/P/Big.cs", "method|src/P/Big.cs|BigPart805"], before.Entries.Keys);
        var after = CodeSizeScan.Measure(new Dictionary<string, string> { ["src/P/Big.cs"] = single["src/P/Big.cs"].Replace("        x0++;\n", "        x0++;\n        y++;\n", StringComparison.Ordinal) });
        var grew = Evaluate(after.Entries, before.Entries, after.ClassesInFile).Failures;
        Assert.Equal(2, grew.Count);
        Assert.StartsWith("class|P|App.Big: grew from 811 to 812", grew[0], StringComparison.Ordinal);
        Assert.StartsWith("method|src/P/Big.cs|BigPart805: grew from 808 to 809", grew[1], StringComparison.Ordinal);
    }

    // A refusal is enough to act on: which file and line, how much has to go, and what to do.
    [Fact]
    public void A_refusal_names_the_place_the_amount_and_the_way_out()
    {
        static string Part(int statements) => $"namespace App;\n\npublic sealed partial class Job\n{{\n    void M{statements}()\n    {{\n{string.Concat(Enumerable.Repeat("        x++;\n", statements))}    }}\n}}\n";
        var scan = CodeSizeScan.Measure(new Dictionary<string, string>
        {
            ["src/P/Job.cs"] = Part(150),
            ["src/P/Job.Rest.cs"] = Part(700),
            ["src/P/Line.cs"] = $"namespace App;\nclass Line\n{{\n    string s = \"{new string('x', MaxLineLength)}\";\n}}\n",
        });
        var baseline = new Dictionary<string, int> { ["class|P|App.Job"] = 861, ["class-files|P|App.Job"] = 2, ["method|src/P/Job.Rest.cs|M700"] = 703 };

        Assert.Equal([
            "class|P|App.Job: grew from 861 to 862 code lines (take 1 code lines out: move a method into another class (a helper, a policy), or shorten or remove lines; another partial file does not make it smaller)"
                + "\n    where: src/P/Job.Rest.cs (706), src/P/Job.cs (156)",
            "long-lines|src/P/Line.cs: new, 1 long lines (break 1 of these lines so that each part has at most 250 characters)\n    where: line 4 (268 characters)"],
            Evaluate(scan.Entries, baseline, scan.ClassesInFile, scan.Places).Failures);
        baseline.Remove("method|src/P/Job.Rest.cs|M700");
        Assert.Contains("method|src/P/Job.Rest.cs|M700: new, 703 code lines (take 504 code lines out: move a block into a method of its own, or shorten or remove lines)\n    where: starts at line 5",
            Evaluate(scan.Entries, baseline, scan.ClassesInFile, scan.Places).Failures);
    }

    [Fact]
    public void Baseline_round_trips_and_is_ordered_ordinally()
    {
        var entries = new SortedDictionary<string, int>(StringComparer.Ordinal) { ["file|b.cs"] = 900, ["class|P|N.B"] = 1000, ["class|P|N.b"] = 801, ["long-lines|a.cs"] = 1 };
        var text = Format(entries);
        Assert.DoesNotContain('\r', text);
        var rows = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(row => row[0] != '#').ToArray();
        Assert.Equal(["class|P|N.B|1000", "class|P|N.b|801", "file|b.cs|900", "long-lines|a.cs|1"], rows);
        Assert.Equal(entries, new SortedDictionary<string, int>(ParseBaseline(text.Replace("\n", "\r\n", StringComparison.Ordinal).Split('\n')), StringComparer.Ordinal));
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
    public void Scanner_measures_every_overload_and_applies_the_minimum()
    {
        var body = string.Concat(Enumerable.Repeat("        x++;\n", 8));
        var source = "class C\n{\n    void M()\n    {\n    }\n    void M(int x)\n    {\n" + body + "    }\n}\n";
        Assert.Equal(11, CodeSizeScan.Methods(source, minimumLines: 5)["M"]);
        Assert.Empty(CodeSizeScan.Methods(source, minimumLines: 12));
        // Both over the minimum: the longest keeps the name, the next one is measured as "M (2)".
        var both = CodeSizeScan.Methods(source, minimumLines: 3);
        Assert.Equal(["M", "M (2)"], both.Keys);
        Assert.Equal([11, 3], both.Values);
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

    [Fact]
    public void Scanner_sums_a_class_over_its_partial_files_whatever_the_line_endings()
    {
        var first = "using System;\n\nnamespace App.Jobs;\n\n// A comment before the class is not part of it.\n[Obsolete(\"{\")]\npublic sealed partial class Job(int id)\n{\n    private sealed class Inner\n    {\n    }\n\n    void M() { }\n}\n";
        var second = "namespace App.Jobs;\n\npublic sealed partial class Job\n{\n    void N()\n    {\n    }\n}\n\ninternal static class Helper\n{\n}\n";
        foreach (var crlf in new[] { false, true })
        {
            var one = CodeSizeScan.Types(crlf ? first.Replace("\n", "\r\n") : first);
            var two = CodeSizeScan.Types(crlf ? second.Replace("\n", "\r\n") : second);
            Assert.Equal(["App.Jobs.Job"], one.Keys);
            Assert.Equal(["App.Jobs.Helper", "App.Jobs.Job"], two.Keys.OrderBy(key => key, StringComparer.Ordinal));
            // 9 lines (attribute to closing brace, the nested class inside) less one blank line, + 6 lines.
            Assert.Equal(14, one["App.Jobs.Job"] + two["App.Jobs.Job"]);
            Assert.Equal(3, two["App.Jobs.Helper"]);
            // Over a tree the two parts are one type: Job and Helper, two types.
            Assert.Equal(2, CodeSizeScan.Measure(new Dictionary<string, string> { ["src/P/A.cs"] = first, ["src/P/B.cs"] = second }).TypeCount);
        }
    }

    [Fact]
    public void Scanner_reads_every_kind_of_type_block_namespaces_and_generic_arity_but_no_method_or_constraint()
    {
        var source = """
            namespace Outer
            {
                namespace Inner
                {
                    public interface IThing<in TKey, out TValue>
                        where TKey : class
                    {
                        void Run<T>() where T : class;
                    }
                    public readonly record struct Point(int X, int Y)
                    {
                        public int Sum => X + Y;
                    }
                }
                public abstract record Shape(string Name) : Base(Name)
                {
                    public void Generic<T>() where T : class
                    {
                        var text = "class Fake { }";
                    }
                }
                public enum Colour
                {
                    Red,
                }
                internal struct Pair<T>
                {
                }
                internal struct Pair
                {
                }
            }
            file sealed class Loose
            {
            }
            """;
        var types = CodeSizeScan.Types(source);
        Assert.Equal(["Loose", "Outer.Inner.IThing`2", "Outer.Inner.Point", "Outer.Pair", "Outer.Pair`1", "Outer.Shape"], types.Keys.OrderBy(key => key, StringComparer.Ordinal));
        Assert.Equal(5, types["Outer.Inner.IThing`2"]);
        Assert.Equal(4, types["Outer.Inner.Point"]);
        Assert.Equal(7, types["Outer.Shape"]);
        Assert.Equal(3, types["Loose"]);
    }

    [Theory]
    [InlineData("src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/ProductJobService.cs", "MarketplaceHub.Infrastructure")]
    [InlineData("src/MarketplaceHub.Worker/Worker.cs", "MarketplaceHub.Worker")]
    public void Project_is_the_folder_under_src(string path, string project)
    {
        Assert.Equal(project, CodeSizeScan.Project(path));
    }
}
