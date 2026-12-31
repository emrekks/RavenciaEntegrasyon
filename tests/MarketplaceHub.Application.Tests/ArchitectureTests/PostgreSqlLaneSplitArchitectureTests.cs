using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// 10 Dec 2026: Validate's backend-postgres matrix (.github/workflows/ci.yml) splits the PostgreSQL tests by class-name
// filters; main-3 was the complement of the others, so a day of new classes all landed in main-3 and it hit its timeout.
// Each job asks .github/scripts/ci-lanes.mjs for its filter (31 Dec 2026); the test asks the same script for all of them.
// This test applies the real matrix filters to every PostgreSQL test method of this assembly (class FQN + the traits
// Category=PostgreSql and PostgreSqlLane): each must run in exactly one lane (none twice, none never), and no lane may
// hold more than MaxMethodsPerLane methods, so growth asks for a split here, not at the timeout. Listed methods are a
// proxy for time (a theory counts once); 2244 test runs of ~1480 non-lane methods took 13-21 min in main-3 on 10 Dec.
public sealed class PostgreSqlLaneSplitArchitectureTests
{
    // main-3 held ~710 methods after the split (about 7 min on a normal runner, 11 on a slow one).
    private const int MaxMethodsPerLane = 800;

    private sealed record PgTest(string FullName, string? Lane);

    private static List<PgTest> Tests() => [.. typeof(PostgreSqlLaneSplitArchitectureTests).Assembly.GetTypes()
        .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Select(method => (type, method, attribute: method.GetCustomAttributes(inherit: true).FirstOrDefault(IsPostgreSqlAttribute)))
            .Where(x => x.attribute is not null)
            .Select(x => new PgTest($"{x.type.FullName}.{x.method.Name}", LaneOf(x.attribute!))))];

    private static bool IsPostgreSqlAttribute(object attribute) =>
        attribute is PostgreSqlFactAttribute or PostgreSqlTheoryAttribute or PostgreSqlScaleFactAttribute;

    private static string? LaneOf(object attribute) => attribute switch
    {
        PostgreSqlFactAttribute fact => fact.Lane,
        PostgreSqlTheoryAttribute theory => theory.Lane,
        PostgreSqlScaleFactAttribute scale => scale.Lane,
        _ => null,
    };

    private static List<(string Lane, string Filter)> MatrixLanes()
    {
        var yaml = File.ReadAllText(Path.Combine(TestRepository.Root(), ".github", "workflows", "ci.yml")).Replace("\r\n", "\n");
        var block = Regex.Match(yaml, @"# BEGIN ci-lanes postgres:.*?# END ci-lanes postgres", RegexOptions.Singleline).Value;
        // A job runs one lane, or two side by side (pair): both count as lanes.
        var names = Regex.Matches(block, @"^\s*(?:- lane|pair): (?<lane>\S+)$", RegexOptions.Multiline).Select(match => match.Groups["lane"].Value).ToList();
        Assert.True(names.Count >= 2, "The backend-postgres matrix (lane names) was not found in ci.yml.");
        var lanes = ScriptLanes();
        // The jobs of ci.yml are the lanes of the script: none without a job, none twice.
        Assert.Equal(lanes.Select(lane => lane.Lane).Order(StringComparer.Ordinal), names.Order(StringComparer.Ordinal));
        return lanes;
    }

    private static List<(string Lane, string Filter)> ScriptLanes()
    {
        var start = new ProcessStartInfo("node") { WorkingDirectory = TestRepository.Root(), RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { ".github/scripts/ci-lanes.mjs", "--lanes", "postgres" }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var json = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"ci-lanes.mjs --lanes postgres failed: {error.Result}");
        using var document = JsonDocument.Parse(json);
        return [.. document.RootElement.EnumerateArray().Select(lane => (lane.GetProperty("name").GetString()!, lane.GetProperty("filter").GetString()!))];
    }

    [Fact]
    public void EveryPostgreSqlTestRunsInExactlyOneLaneAndNoLaneIsTooBig()
    {
        var tests = Tests();
        Assert.True(tests.Count > 1000, $"Only {tests.Count} PostgreSQL test methods found: the attribute scan is broken.");
        var lanes = MatrixLanes();
        var perLane = lanes.ToDictionary(lane => lane.Lane, _ => new List<string>());
        var uncovered = new List<string>();
        var duplicated = new List<string>();
        foreach (var test in tests)
        {
            var hits = lanes.Where(lane => LaneFilter.Matches(lane.Filter, test.FullName, test.Lane)).Select(lane => lane.Lane).ToList();
            if (hits.Count == 0) uncovered.Add(test.FullName);
            else if (hits.Count > 1) duplicated.Add($"{test.FullName} -> {string.Join(", ", hits)}");
            foreach (var hit in hits) perLane[hit].Add(test.FullName);
        }

        Assert.True(uncovered.Count == 0, $"PostgreSQL tests no backend-postgres lane runs (the lanes come from .github/scripts/ci-lanes.mjs):\n    {string.Join("\n    ", uncovered.Take(20))}");
        Assert.True(duplicated.Count == 0, $"PostgreSQL tests that run in more than one lane:\n    {string.Join("\n    ", duplicated.Take(20))}");
        var tooBig = perLane.Where(x => x.Key != "load" && x.Value.Count > MaxMethodsPerLane)
            .Select(x => $"{x.Key}: {x.Value.Count} methods (limit {MaxMethodsPerLane})").ToList();
        Assert.True(tooBig.Count == 0, "A PostgreSQL lane grew past its budget: measure the class times again or add a lane "
            + "(.github/scripts/ci-lanes.json, then node .github/scripts/ci-lanes.mjs --write).\n    " + string.Join("\n    ", tooBig)
            + "\nPer lane: " + string.Join(", ", perLane.Select(x => $"{x.Key} {x.Value.Count}")));
    }

    // The filter language of dotnet test that ci.yml uses: Name = / != / ~ / !~ Value, & and |, parentheses. Contains and
    // equality compare ignoring case (as vstest does for FullyQualifiedName and traits). A missing trait never equals
    // anything, so "PostgreSqlLane!=Load" holds for a test without a lane.
    internal static class LaneFilter
    {
        public static bool Matches(string filter, string fullName, string? lane)
        {
            var position = 0;
            var result = Or(filter, ref position, fullName, lane);
            if (position != filter.Length) throw new FormatException($"Unexpected text at {position} in filter: {filter}");
            return result;
        }

        private static bool Or(string text, ref int position, string fullName, string? lane)
        {
            var value = And(text, ref position, fullName, lane);
            while (position < text.Length && text[position] == '|')
            {
                position++;
                var right = And(text, ref position, fullName, lane);
                value |= right;
            }
            return value;
        }

        private static bool And(string text, ref int position, string fullName, string? lane)
        {
            var value = Primary(text, ref position, fullName, lane);
            while (position < text.Length && text[position] == '&')
            {
                position++;
                var right = Primary(text, ref position, fullName, lane);
                value &= right;
            }
            return value;
        }

        private static bool Primary(string text, ref int position, string fullName, string? lane)
        {
            if (text[position] == '(')
            {
                position++;
                var inner = Or(text, ref position, fullName, lane);
                if (position >= text.Length || text[position] != ')') throw new FormatException($"Missing ')' in filter: {text}");
                position++;
                return inner;
            }
            var match = Regex.Match(text[position..], @"^(?<name>[A-Za-z]+)(?<op>!=|!~|=|~)(?<value>[^&|()]*)");
            if (!match.Success) throw new FormatException($"Cannot read a filter term at {position}: {text}");
            position += match.Length;
            var value = match.Groups["value"].Value;
            var actual = match.Groups["name"].Value switch
            {
                "FullyQualifiedName" => fullName,
                "Category" => "PostgreSql",
                "PostgreSqlLane" => lane,
                var other => throw new FormatException($"Unknown filter property {other}"),
            };
            return match.Groups["op"].Value switch
            {
                "=" => actual is not null && string.Equals(actual, value, StringComparison.OrdinalIgnoreCase),
                "!=" => actual is null || !string.Equals(actual, value, StringComparison.OrdinalIgnoreCase),
                "~" => actual is not null && actual.Contains(value, StringComparison.OrdinalIgnoreCase),
                _ => actual is null || !actual.Contains(value, StringComparison.OrdinalIgnoreCase),
            };
        }
    }
}
