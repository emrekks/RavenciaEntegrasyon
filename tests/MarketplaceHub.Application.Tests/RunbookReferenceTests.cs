using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A runbook is read in an emergency, so every name it gives must be real. For every docs/RUNBOOK-*.md this checks that the
// scripts and files it cites (also inside code fences, where the commands are), the `bash …` targets, the systemd units and
// timers, the compose services (by `docker compose … <verb> <service>` and by `marketplacehub-<service>-<n>` container names)
// and the npm/make scripts exist in the repository. tests/ops/test-disaster-runbook.sh does the same for RUNBOOK-FELAKET's
// flags and secret files; this one covers all four runbooks and the unit/service/script names.
public sealed partial class RunbookReferenceTests
{
    // Names that live on the server alone, never in git. Each has its reason; a new entry needs one. A name that is merely
    // misspelt or was renamed in the repo is fixed in the runbook, not listed here.
    private static readonly (string Prefix, string Reason)[] ServerOnly =
    [
        ("deploy/secrets", "Secret files are gitignored and exist on the server only (the runbooks tell where to put them)."),
        ("deploy/.ssh/", "authorized_keys of the deploy user is created on the server by install-ci-deploy.sh."),
        ("deploy/compose/compose.eski.yaml", "The compose file of the retired AWS host, kept on the old server only; FELAKET step 0 reads it there."),
        ("deploy/compose/compose.production.eski.yaml", "The production override of the retired AWS host, kept on the old server only."),
    ];

    [GeneratedRegex(@"(?<![\w./-])(?<path>(?:src|deploy|docs|tests|scripts|\.github|\.claude)/[A-Za-z0-9_./-]*[A-Za-z0-9_])")]
    private static partial Regex RootedPathRegex();

    [GeneratedRegex(@"(?<![\w.-])(?<unit>ravencia-[a-z0-9-]+(?:@[a-z0-9-]*)?\.(?:service|timer))")]
    private static partial Regex UnitRegex();

    // `compose … up -d --no-deps api worker`: every plain lower-case word after `up` is a service (flags have a dash, values `=`/digits).
    [GeneratedRegex(@"(?<![\w-])up (?<args>[^\n|;&`)]*)")]
    private static partial Regex ComposeUpRegex();

    [GeneratedRegex(@"com\.docker\.compose\.service=(?<service>[a-z][a-z-]*)")]
    private static partial Regex ServiceLabelRegex();

    [GeneratedRegex(@"\bmarketplacehub-(?<service>[a-z][a-z-]*)-\d+\b")]
    private static partial Regex ContainerRegex();

    [GeneratedRegex(@"\bnpm run (?<script>[A-Za-z0-9:_-]+)")]
    private static partial Regex NpmRegex();

    [GeneratedRegex(@"(?<![\w-])make (?<target>[a-z][a-z0-9_-]*)")]
    private static partial Regex MakeRegex();

    [GeneratedRegex(@"^  (?<name>[a-z][a-z0-9-]*):\s*$")]
    private static partial Regex ServiceKeyRegex();

    [Fact]
    public void Runbooks_ExistAndAreChecked()
    {
        Assert.True(Runbooks().Count >= 4, "Fewer than four docs/RUNBOOK-*.md found; the glob may be broken.");
    }

    [Fact]
    public void Runbooks_EveryCitedScriptAndFileExists()
    {
        var root = TestRepository.Root();
        var problems = new List<string>();
        var count = 0;
        foreach (var (name, lines) in Runbooks())
            for (var i = 0; i < lines.Length; i++)
                foreach (Match match in RootedPathRegex().Matches(lines[i]))
                {
                    var path = match.Groups["path"].Value.TrimEnd('.', '/');
                    var next = match.Index + match.Length < lines[i].Length ? lines[i][match.Index + match.Length] : ' ';
                    if (IsPlaceholder(path) || next is '*' or '<' or '$' or '{') continue;
                    if (path.EndsWith('/') || ServerOnly.Any(entry => path.StartsWith(entry.Prefix, StringComparison.Ordinal))) continue;
                    count++;
                    if (!File.Exists(Path.Combine(root, path)) && !Directory.Exists(Path.Combine(root, path))) problems.Add($"{name}:{i + 1} missing {path}");
                }

        Assert.True(count > 50, "Almost no path was checked; the pattern may be broken.");
        Assert.True(problems.Count == 0, "Runbook paths that do not exist (fix the runbook; list only server-only names in ServerOnly):\n" + string.Join('\n', problems));
    }

    [Fact]
    public void Runbooks_EveryBashTargetExists()
    {
        var root = TestRepository.Root();
        var problems = new List<string>();
        var count = 0;
        foreach (var (name, lines) in Runbooks())
            for (var i = 0; i < lines.Length; i++)
                foreach (Match match in Regex.Matches(lines[i], @"(?<![\w-])bash (?:-[A-Za-z]+ )*(?<target>[^\s`|;&)]+)"))
                {
                    var target = match.Groups["target"].Value;
                    if (IsPlaceholder(target) || target.StartsWith('-')) continue;
                    count++;
                    if (!target.EndsWith(".sh", StringComparison.Ordinal)) continue; // `bash -c`, `sudo bash` pipes and the like are not repository targets
                    if (ServerOnly.Any(entry => target.StartsWith(entry.Prefix, StringComparison.Ordinal))) continue;
                    if (!File.Exists(Path.Combine(root, target))) problems.Add($"{name}:{i + 1} bash target {target} does not exist");
                }

        Assert.True(count > 5, "Almost no bash target was checked; the pattern may be broken.");
        Assert.True(problems.Count == 0, "Runbook bash targets that do not exist:\n" + string.Join('\n', problems));
    }

    [Fact]
    public void Runbooks_EverySystemdUnitAndTimerExists()
    {
        var units = Directory.GetFiles(Path.Combine(TestRepository.Root(), "deploy", "systemd"))
            .Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal);
        var problems = new List<string>();
        var count = 0;
        foreach (var (name, lines) in Runbooks())
            for (var i = 0; i < lines.Length; i++)
                foreach (Match match in UnitRegex().Matches(lines[i]))
                {
                    // A template instance (ravencia-alert@deneme.service) is the file ravencia-alert@.service.
                    var unit = Regex.Replace(match.Groups["unit"].Value, "@[a-z0-9-]+\\.", "@.");
                    count++;
                    if (!units.Contains(unit)) problems.Add($"{name}:{i + 1} unit {match.Groups["unit"].Value} is not in deploy/systemd");
                }

        Assert.True(count > 10, "Almost no unit was checked; the pattern may be broken.");
        Assert.True(problems.Count == 0, "Runbook units that do not exist:\n" + string.Join('\n', problems));
    }

    [Fact]
    public void Runbooks_EveryComposeServiceExists()
    {
        var services = ComposeServices();
        Assert.Contains("api", services);
        Assert.Contains("postgres", services);
        var problems = new List<string>();
        var count = 0;
        foreach (var (name, lines) in Runbooks())
            for (var i = 0; i < lines.Length; i++)
            {
                foreach (Match match in ContainerRegex().Matches(lines[i]))
                {
                    count++;
                    if (!services.Contains(match.Groups["service"].Value)) problems.Add($"{name}:{i + 1} container {match.Value}: no compose service {match.Groups["service"].Value}");
                }

                foreach (Match match in ServiceLabelRegex().Matches(lines[i]))
                {
                    count++;
                    if (!services.Contains(match.Groups["service"].Value)) problems.Add($"{name}:{i + 1} label service {match.Groups["service"].Value}: no such compose service");
                }

                var composeContext = lines[i].Contains("compose", StringComparison.Ordinal)
                    || (i > 0 && lines[i - 1].Contains("compose", StringComparison.Ordinal) && lines[i - 1].TrimEnd().EndsWith('\\'));
                if (!composeContext) continue;
                foreach (Match match in ComposeUpRegex().Matches(lines[i]))
                    foreach (var word in match.Groups["args"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(word => Regex.IsMatch(word, "^[a-z][a-z-]*$")))
                    {
                        count++;
                        if (!services.Contains(word)) problems.Add($"{name}:{i + 1} compose up {word}: no such compose service");
                    }
            }

        Assert.True(count > 5, "Almost no compose service was checked; the pattern may be broken.");
        Assert.True(problems.Count == 0, "Runbook compose services that do not exist:\n" + string.Join('\n', problems));
    }

    [Fact]
    public void Runbooks_EveryNpmAndMakeScriptExists()
    {
        var root = TestRepository.Root();
        var scripts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var package in Directory.GetFiles(root, "package.json", SearchOption.AllDirectories).Select(path => (Full: path, Relative: Path.GetRelativePath(root, path))).Where(package => !package.Relative.Contains("node_modules", StringComparison.Ordinal) && !package.Relative.Contains(".claude", StringComparison.Ordinal)).Select(package => package.Full))
        {
            using var json = JsonDocument.Parse(File.ReadAllText(package));
            if (json.RootElement.TryGetProperty("scripts", out var element)) foreach (var script in element.EnumerateObject()) scripts.Add(script.Name);
        }

        var makefile = Path.Combine(root, "Makefile");
        var targets = File.Exists(makefile)
            ? Regex.Matches(File.ReadAllText(makefile), @"^(?<t>[a-z][a-z0-9_-]*):", RegexOptions.Multiline).Select(match => match.Groups["t"].Value).ToHashSet(StringComparer.Ordinal)
            : [];
        // The runbooks cite none today, so the check itself is shown on seeded lines: a real script passes, a wrong one is named.
        Assert.Contains("typecheck", scripts);
        Assert.Equal(["SEEDED:2 npm run yok-boyle: no such package.json script", "SEEDED:3 make yok-boyle: no such Makefile target"],
            ScriptProblems("SEEDED", ["npm run typecheck", "`npm run yok-boyle`", "make yok-boyle"], scripts, targets));
        var problems = Runbooks().SelectMany(runbook => ScriptProblems(runbook.Name, runbook.Lines, scripts, targets)).ToList();

        Assert.True(problems.Count == 0, "Runbook npm/make scripts that do not exist:\n" + string.Join('\n', problems));
    }

    private static List<string> ScriptProblems(string name, string[] lines, HashSet<string> scripts, HashSet<string> targets)
    {
        var problems = new List<string>();
        for (var i = 0; i < lines.Length; i++)
        {
            foreach (Match match in NpmRegex().Matches(lines[i]))
                if (!scripts.Contains(match.Groups["script"].Value)) problems.Add($"{name}:{i + 1} npm run {match.Groups["script"].Value}: no such package.json script");
            foreach (Match match in MakeRegex().Matches(lines[i]))
                if (!targets.Contains(match.Groups["target"].Value)) problems.Add($"{name}:{i + 1} make {match.Groups["target"].Value}: no such Makefile target");
        }
        return problems;
    }

    private static bool IsPlaceholder(string text) => text.IndexOfAny(['<', '>', '*', '{', '}', '…', '$', '\'', '"']) >= 0 || text.Contains("...", StringComparison.Ordinal);

    private static HashSet<string> ComposeServices()
    {
        var services = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in new[] { "compose.yaml", "compose.production.yaml" })
        {
            var inServices = false;
            foreach (var line in File.ReadAllLines(Path.Combine(TestRepository.Root(), "deploy", "compose", file)))
            {
                if (line.Length > 0 && !char.IsWhiteSpace(line[0]) && !line.StartsWith('#')) inServices = line.StartsWith("services:", StringComparison.Ordinal);
                if (!inServices) continue;
                var match = ServiceKeyRegex().Match(line);
                if (match.Success) services.Add(match.Groups["name"].Value);
            }
        }

        return services;
    }

    private static List<(string Name, string[] Lines)> Runbooks() =>
        Directory.GetFiles(Path.Combine(TestRepository.Root(), "docs"), "RUNBOOK-*.md")
            .OrderBy(file => file, StringComparer.Ordinal)
            .Select(file => (Name: "docs/" + Path.GetFileName(file), Lines: File.ReadAllLines(file)))
            .ToList();
}
