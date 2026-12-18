using System.Text.Json.Nodes;
using Xunit;
using Xunit.Abstractions;

namespace MarketplaceHub.Application.Tests.Contracts;

// GoldenStore and GoldenDelta: a golden stored as changes rebuilds its exact text, and every checked-in golden does.
public sealed class GoldenStoreTests(ITestOutputHelper output)
{
    private const string CompactVariable = "MARKETPLACEHUB_COMPACT_GOLDENS";

    private static string Fixtures() => Path.Combine(TestRepository.TestProject(), "Fixtures");

    [Fact]
    public void Every_checked_in_golden_is_stored_once_and_rebuilds_to_json()
    {
        var stored = GoldenStore.List(Fixtures());
        Assert.True(stored.Count > 600, $"Only {stored.Count} goldens found under Fixtures/.");
        var twice = stored.GroupBy(entry => entry.GoldenPath).Where(group => group.Count() > 1).Select(group => group.Key).ToList();
        Assert.True(twice.Count == 0, "Stored in both forms (delete the stale one):\n" + string.Join('\n', twice));
        var problems = new List<string>();
        foreach (var (golden, _) in stored)
        {
            try
            {
                var text = GoldenStore.Read(Fixtures(), Fixtures(), golden)!;
                JsonNode.Parse(text);
                if (!text.EndsWith('\n')) problems.Add($"{golden}: no final newline");
            }
            catch (Exception exception) when (exception is InvalidDataException or System.Text.Json.JsonException)
            {
                problems.Add($"{golden}: {exception.Message}");
            }
        }
        Assert.True(problems.Count == 0, string.Join('\n', problems));
    }

    private const string Base = """
        {
          "Rows": [
            {
              "Id": "row-a1",
              "Status": "Sent",
              "Total": 10,
              "Note": null
            }
          ],
          "Tail": true
        }

        """;

    private const string Target = """
        {
          "Rows": [
            {
              "Id": "row-a1",
              "Status": "Failed",
              "Total": 10,
              "Note": null
            },
            {
              "Id": "row-a2",
              "Status": "Failed",
              "Total": 10,
              "Note": null
            },
            {
              "Id": "row-a3",
              "Status": "Failed",
              "Total": 10,
              "Note": "late"
            }
          ],
          "Tail": true
        }

        """;

    [Fact]
    public void A_delta_on_a_base_and_on_itself_rebuilds_the_exact_text()
    {
        var delta = GoldenDelta.Encode(Target, "base.golden.json", Base)!;
        Assert.Equal("base.golden.json", GoldenDelta.BaseOf(delta));
        Assert.Equal(Target, GoldenDelta.Decode(delta, Base));
        // The later rows are written as the first one with its id swapped.
        Assert.Contains("@ 3-8 \"a1\"→\"a2\"  Rows[1]", delta, StringComparison.Ordinal);
        Assert.Contains("~      \"Status\": \"Failed\",", delta, StringComparison.Ordinal);

        var self = GoldenDelta.Encode(Target, null, null)!;
        Assert.Null(GoldenDelta.BaseOf(self));
        Assert.Equal(Target, GoldenDelta.Decode(self, null));
        // Without a final newline, with CRLF in the delta file, with an empty text.
        Assert.Equal("a\nb", GoldenDelta.Decode(GoldenDelta.Encode("a\nb", null, null)!, null));
        Assert.Equal(Target, GoldenDelta.Decode(delta.Replace("\n", "\r\n", StringComparison.Ordinal), Base));
        Assert.Equal("", GoldenDelta.Decode(GoldenDelta.Encode("", null, null)!, null));
    }

    [Theory]
    [InlineData("=2\n-wrong\n", "the source line reads")]
    [InlineData("=9\n", "the base has no more lines")]
    [InlineData("=1\n", "the base has 3 lines, the delta used 1")]
    [InlineData("=3\n@ 1-3\n=1\n", "it was not read to its end")]
    [InlineData("=3\n@ 2-9\n", "are not all written yet")]
    [InlineData("=3\n?\n", "unknown operation")]
    [InlineData("=3\n\n+x\n", "is empty")]
    public void A_broken_delta_says_where(string operations, string message)
    {
        var exception = Assert.Throws<InvalidDataException>(() => GoldenDelta.Decode($"{GoldenDelta.Header} base: b.golden.json\n{operations}", "one\ntwo\nthree"));
        Assert.Contains(message, exception.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => GoldenDelta.Decode("{ \"not\": \"a delta\" }\n", null));
    }

    [Fact]
    public void A_re_record_keeps_the_goldens_built_on_it_and_reports_the_changed_lines()
    {
        var root = Path.Combine(Path.GetTempPath(), "golden-store-" + Guid.NewGuid().ToString("N"));
        try
        {
            var folder = Path.Combine(root, "Jobs");
            Directory.CreateDirectory(folder);
            var big = string.Concat(Enumerable.Range(0, 60).Select(index => $"  \"Line{index}\": {index},\n"));
            string Golden(string status) => "{\n" + big + $"  \"Status\": \"{status}\"\n}}\n";
            File.WriteAllText(Path.Combine(folder, "a.golden.json"), Golden("Sent"));
            File.WriteAllText(Path.Combine(folder, "b.golden.json"), Golden("Failed"));
            var compacted = GoldenStore.Compact(root);
            Assert.Equal(2, compacted.Goldens);
            Assert.Equal(1, compacted.Bases);
            Assert.Equal(1, compacted.OnABase);
            Assert.True(compacted.LinesAfter < compacted.LinesBefore);
            var (baseName, dependant) = File.Exists(Path.Combine(folder, "b.golden.delta")) ? ("a", "b") : ("b", "a");
            var dependantText = GoldenStore.Read(root, root, $"Jobs/{dependant}.golden.json");

            // The base is re-recorded: the golden built on it still rebuilds its own unchanged text.
            var account = GoldenStore.Write(root, $"Jobs/{baseName}.golden.json", Golden("Cancelled"));
            Assert.Contains("-  \"Status\": ", account, StringComparison.Ordinal);
            Assert.Contains("+  \"Status\": \"Cancelled\"", account, StringComparison.Ordinal);
            Assert.Contains($"Jobs/{dependant}.golden.json", account, StringComparison.Ordinal);
            Assert.Equal(Golden("Cancelled"), GoldenStore.Read(root, root, $"Jobs/{baseName}.golden.json"));
            Assert.Equal(dependantText, GoldenStore.Read(root, root, $"Jobs/{dependant}.golden.json"));
            Assert.Equal(GoldenDelta.Header + $" base: {baseName}.golden.json", File.ReadAllLines(Path.Combine(folder, $"{dependant}.golden.delta"))[0]);

            // The dependant is re-recorded on its base; the same text again writes nothing.
            Assert.NotNull(GoldenStore.Write(root, $"Jobs/{dependant}.golden.json", Golden("Returned")));
            Assert.Equal(Golden("Returned"), GoldenStore.Read(root, root, $"Jobs/{dependant}.golden.json"));
            Assert.Null(GoldenStore.Write(root, $"Jobs/{dependant}.golden.json", Golden("Returned")));
            // A small new golden is stored in full.
            Assert.Equal("new golden, 1 lines", GoldenStore.Write(root, "Jobs/c.golden.json", "{}\n"));
            Assert.True(File.Exists(Path.Combine(folder, "c.golden.json")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // MARKETPLACEHUB_COMPACT_GOLDENS=1 dotnet test tests/MarketplaceHub.Application.Tests --filter GoldenStoreTests
    // stores every golden under Fixtures/ in its smallest form (bases picked anew per folder). No expected text changes:
    // Compact reads each one back and compares it before it returns. Lower GoldenSizeBaseline.txt afterwards.
    [Fact]
    public void Goldens_are_compacted_only_when_asked()
    {
        if (Environment.GetEnvironmentVariable(CompactVariable) != "1") return;
        var result = GoldenStore.Compact(Fixtures());
        output.WriteLine(result.ToString());
        Console.WriteLine($"[golden] compacted: {result}");
    }

    [Fact]
    public void Describe_names_the_path_of_each_changed_hunk()
    {
        var account = GoldenDelta.Describe(Base, Base.Replace("\"Sent\"", "\"Failed\"", StringComparison.Ordinal));
        Assert.StartsWith("1 line(s) removed, 1 added\n@@ line 5  Rows[0].Status\n", account, StringComparison.Ordinal);
        Assert.Contains("+      \"Status\": \"Failed\",", account, StringComparison.Ordinal);
    }
}
