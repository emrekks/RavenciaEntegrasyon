using System.Globalization;
using System.Text;
using MarketplaceHub.Application.Tests.Contracts;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The golden tier of the size ratchet (independent score Y1, 18 Dec 2026): the checked-in goldens had grown to 703 files and
// 540,570 lines, 105,000 of them in two days, and nobody reads a re-record that size. The goldens are now stored as changes
// to a sibling golden and to themselves where that is smaller (GoldenStore, GoldenDelta), and this ratchet keeps them small:
// what is measured is the stored file, a ".golden.json" or ".golden.delta" under Fixtures/. GoldenSizeBaseline.txt records
// the total stored lines and every file over the ceiling of 1,500 lines; the total and a recorded file may not grow, and no
// other file may cross the ceiling. A golden that grows is first compacted (MARKETPLACEHUB_COMPACT_GOLDENS=1, see
// GoldenStoreTests), or split into scenarios that each pin less; a fall is lowered with
//   MARKETPLACEHUB_WRITE_SIZE_BASELINE=1 dotnet test tests/MarketplaceHub.Application.Tests --filter GoldenSizeRatchetTests
// which refuses to raise or add anything (MARKETPLACEHUB_SIZE_ALLOW_RAISE=1 is for a person who has decided to record new
// golden lines, e.g. a new characterization that no compaction can shrink).
public sealed class GoldenSizeRatchetTests(Xunit.Abstractions.ITestOutputHelper output)
{
    internal const int MaxFileLines = 1500;
    private const string TotalKey = "total";

    private static string BaselinePath() => Path.Combine(TestRepository.TestProject(), "GoldenSizeBaseline.txt");

    // Stored file (path under Fixtures/) -> its lines, plus the "total" over all of them.
    private static SortedDictionary<string, int> Measure()
    {
        var root = Path.Combine(TestRepository.TestProject(), "Fixtures");
        var sizes = GoldenStore.List(root).ToDictionary(
            entry => Path.GetRelativePath(root, entry.StoredFile).Replace('\\', '/'),
            entry => GoldenDelta.LineCount(File.ReadAllText(entry.StoredFile).Replace("\r\n", "\n", StringComparison.Ordinal)),
            StringComparer.Ordinal);
        var result = new SortedDictionary<string, int>(StringComparer.Ordinal) { [TotalKey] = sizes.Values.Sum() };
        foreach (var (path, lines) in sizes) if (lines > MaxFileLines) result[path] = lines;
        Assert.True(sizes.Count > 600, $"Only {sizes.Count} goldens found under Fixtures/: the scan no longer sees them.");
        return result;
    }

    [Fact]
    public void Goldens_gain_no_line_in_total_and_no_file_crosses_1500_lines()
    {
        var current = Measure();
        output.WriteLine($"{current[TotalKey]} stored golden lines, {current.Count - 1} file(s) over {MaxFileLines}.");
        var (failures, lowered) = Evaluate(current, ParseBaseline(File.ReadAllLines(BaselinePath())));
        foreach (var line in lowered) output.WriteLine($"Fell, optionally lower it in GoldenSizeBaseline.txt (never a failure): {line}");
        Assert.True(failures.Count == 0, "Golden size: compact the goldens (MARKETPLACEHUB_COMPACT_GOLDENS=1 dotnet test tests/MarketplaceHub.Application.Tests "
            + "--filter GoldenStoreTests) or pin less per golden; GoldenSizeBaseline.txt is never raised to make room.\n" + string.Join("\n", failures));
    }

    [Fact]
    public void Baseline_is_rewritten_only_when_asked()
    {
        if (Environment.GetEnvironmentVariable("MARKETPLACEHUB_WRITE_SIZE_BASELINE") != "1") return;
        var current = Measure();
        if (Environment.GetEnvironmentVariable("MARKETPLACEHUB_SIZE_ALLOW_RAISE") != "1")
        {
            var (raised, _) = Evaluate(current, ParseBaseline(File.ReadAllLines(BaselinePath())));
            Assert.True(raised.Count == 0, "GoldenSizeBaseline.txt only falls; these would rise or start, baseline not written:\n" + string.Join("\n", raised));
        }
        File.WriteAllText(BaselinePath(), Format(current), new UTF8Encoding(false));
    }

    internal static string Format(SortedDictionary<string, int> entries)
    {
        var builder = new StringBuilder("# Recorded size of the stored goldens (GoldenSizeRatchetTests): path under Fixtures/|lines for every file over 1,500\n")
            .Append("# lines, and total|lines over all of them. The numbers only go down; see the test for how to lower them.\n");
        foreach (var (key, lines) in entries)
            builder.Append(key).Append('|').Append(lines.ToString(CultureInfo.InvariantCulture)).Append('\n');
        return builder.ToString();
    }

    internal static Dictionary<string, int> ParseBaseline(IEnumerable<string> rows)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var raw in rows)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var parts = line.Split('|');
            Assert.True(parts.Length == 2, $"GoldenSizeBaseline.txt: expected path|lines, found: {line}");
            Assert.False(result.ContainsKey(parts[0]), $"GoldenSizeBaseline.txt: {parts[0]} is listed twice.");
            result[parts[0]] = int.Parse(parts[1], CultureInfo.InvariantCulture);
        }
        Assert.True(result.ContainsKey(TotalKey), "GoldenSizeBaseline.txt: the total|lines line is missing.");
        return result;
    }

    // More lines in total or in a recorded file, and a new file over the ceiling, fail; a fall is information.
    internal static (List<string> Failures, List<string> Lowered) Evaluate(IReadOnlyDictionary<string, int> current, IReadOnlyDictionary<string, int> baseline)
    {
        var failures = new List<string>();
        var lowered = new List<string>();
        foreach (var (key, now) in current.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            if (!baseline.TryGetValue(key, out var was))
            {
                failures.Add($"{key}: {now} lines, over the ceiling of {MaxFileLines} for a golden file");
                continue;
            }
            if (now > was) failures.Add(key == TotalKey
                ? $"the goldens grew by {now - was} lines in total, from {was} to {now} (the total may only shrink)"
                : $"{key}: grew by {now - was} lines, from {was} to {now} (a golden over {MaxFileLines} lines may only shrink)");
            else if (now < was) lowered.Add($"{key}: {was} -> {now}");
        }
        lowered.AddRange(baseline.Where(entry => !current.ContainsKey(entry.Key)).OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => $"{entry.Key}: {entry.Value} lines -> at or under the ceiling"));
        return (failures, lowered);
    }

    [Fact]
    public void A_fall_passes_while_growth_and_a_new_large_file_fail()
    {
        var baseline = new Dictionary<string, int> { [TotalKey] = 10_000, ["A/a.golden.delta"] = 2000, ["A/gone.golden.json"] = 1600 };
        var fell = Evaluate(new Dictionary<string, int> { [TotalKey] = 9_000, ["A/a.golden.delta"] = 1900 }, baseline);
        Assert.Empty(fell.Failures);
        Assert.Equal(["A/a.golden.delta: 2000 -> 1900", "total: 10000 -> 9000", "A/gone.golden.json: 1600 lines -> at or under the ceiling"], fell.Lowered);

        var grew = Evaluate(new Dictionary<string, int> { [TotalKey] = 10_001, ["A/a.golden.delta"] = 2001, ["B/new.golden.json"] = 1501 }, baseline);
        Assert.Equal([
            "A/a.golden.delta: grew by 1 lines, from 2000 to 2001 (a golden over 1500 lines may only shrink)",
            "B/new.golden.json: 1501 lines, over the ceiling of 1500 for a golden file",
            "the goldens grew by 1 lines in total, from 10000 to 10001 (the total may only shrink)"], grew.Failures);
    }

    [Fact]
    public void Baseline_round_trips()
    {
        var entries = new SortedDictionary<string, int>(StringComparer.Ordinal) { [TotalKey] = 5, ["B/b.golden.json"] = 1501, ["A/a.golden.delta"] = 1600 };
        var text = Format(entries);
        Assert.DoesNotContain('\r', text);
        Assert.Equal(entries, new SortedDictionary<string, int>(ParseBaseline(text.Replace("\n", "\r\n", StringComparison.Ordinal).Split('\n')), StringComparer.Ordinal));
    }
}
