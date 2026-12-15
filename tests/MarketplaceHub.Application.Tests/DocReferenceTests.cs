using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The lasting documents cite code as `file` › `Symbol`, never as file:line (audit OPS-015): a line number drifts the day the
// code changes. Every cited path must exist in the repository and the cited symbol must occur in that file.
public sealed partial class DocReferenceTests
{
    private static readonly string[] SkippedFolders = ["node_modules", "bin", "obj", ".git", ".local-docs", "dist", "worktrees"];

    [GeneratedRegex(@"[\w./-]+\.(cs|csproj|ts|tsx|js|sh|yml|yaml|json|md|sql|css|conf|props|toml|ps1):\d+")]
    private static partial Regex LineReferenceRegex();

    [GeneratedRegex("`(?<file>[^`\\s]+\\.(?:cs|csproj|ts|tsx|js|sh|yml|yaml|json|md|sql|css|conf|props|toml|ps1))` › (?:`(?<symbol>[^`]+)`|\"(?<text>[^\"]+)\")")]
    private static partial Regex SymbolReferenceRegex();

    [GeneratedRegex("`(?<file>(?:src|deploy|docs|\\.github|\\.claude|tests|scripts)/[^`\\s]+\\.(?:cs|csproj|ts|tsx|js|sh|yml|yaml|json|md|sql|css|conf|props|toml|ps1))`")]
    private static partial Regex RootedPathRegex();

    [GeneratedRegex("[A-Za-z_][A-Za-z0-9_]*")]
    private static partial Regex IdentifierRegex();

    [Fact]
    public void Documents_CiteCodeWithoutLineNumbers()
    {
        var offenders = new List<string>();
        foreach (var (name, lines) in Documents())
        {
            for (var i = 0; i < lines.Length; i++)
            {
                var match = LineReferenceRegex().Match(lines[i]);
                if (match.Success) offenders.Add($"{name}:{i + 1} {match.Value}");
            }
        }

        Assert.True(offenders.Count == 0, "Line-numbered references (cite file + symbol instead):\n" + string.Join('\n', offenders));
    }

    [Fact]
    public void Documents_EveryCitedPathExistsAndHoldsTheCitedSymbol()
    {
        var root = RepoRoot();
        var files = RepoFiles(root);
        var contents = new Dictionary<string, string>(StringComparer.Ordinal);
        var problems = new List<string>();
        var checkedCount = 0;

        foreach (var (name, lines) in Documents())
        {
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                foreach (Match m in RootedPathRegex().Matches(line))
                {
                    var path = m.Groups["file"].Value;
                    if (IsPlaceholder(path)) continue;
                    checkedCount++;
                    if (Resolve(path, files).Count == 0) problems.Add($"{name}:{i + 1} missing file {path}");
                }

                foreach (Match m in SymbolReferenceRegex().Matches(line))
                {
                    var path = m.Groups["file"].Value;
                    if (IsPlaceholder(path)) continue;
                    checkedCount++;
                    var candidates = Resolve(path, files);
                    if (candidates.Count == 0)
                    {
                        problems.Add($"{name}:{i + 1} missing file {path}");
                        continue;
                    }

                    var found = candidates.Any(candidate =>
                    {
                        if (!contents.TryGetValue(candidate, out var text)) contents[candidate] = text = File.ReadAllText(Path.Combine(root, candidate));
                        return m.Groups["text"].Success
                            ? text.Contains(m.Groups["text"].Value, StringComparison.Ordinal)
                            : IdentifierRegex().Matches(m.Groups["symbol"].Value).All(token => text.Contains(token.Value, StringComparison.Ordinal));
                    });
                    if (!found) problems.Add($"{name}:{i + 1} {path} does not contain {(m.Groups["text"].Success ? m.Groups["text"].Value : m.Groups["symbol"].Value)}");
                }
            }
        }

        Assert.True(checkedCount > 100, "The reference check found almost nothing to check; the pattern may be broken.");
        Assert.True(problems.Count == 0, "Broken documentation references:\n" + string.Join('\n', problems));
    }

    private static bool IsPlaceholder(string path) => path.IndexOfAny(['<', '>', '*', '{', '}', '…', '$']) >= 0 || path.Contains("...", StringComparison.Ordinal);

    // A path with a folder resolves from the root or as a suffix under src/ (or any folder); a bare name by file name.
    private static List<string> Resolve(string path, List<string> files)
    {
        var normalized = path.Replace('\\', '/').TrimStart('/');
        if (files.Contains(normalized)) return [normalized];
        return files.Where(f => f.EndsWith("/" + normalized, StringComparison.Ordinal)).ToList();
    }

    private static IEnumerable<(string Name, string[] Lines)> Documents()
    {
        // The lasting documents and the chapters of the İşleyiş Kılavuzu (docs/kilavuz/), which were one file under docs/.
        var docs = Path.Combine(RepoRoot(), "docs");
        var files = Directory.GetFiles(docs, "*.md", SearchOption.TopDirectoryOnly)
            .Concat(Directory.GetFiles(Path.Combine(docs, "kilavuz"), "*.md", SearchOption.TopDirectoryOnly))
            .Select(file => (Path: file, Name: Path.GetRelativePath(RepoRoot(), file).Replace('\\', '/')))
            .OrderBy(file => file.Name, StringComparer.Ordinal);
        foreach (var (file, name) in files)
        {
            var inFence = false;
            var kept = new List<string>();
            foreach (var line in File.ReadAllLines(file))
            {
                if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    inFence = !inFence;
                    kept.Add(string.Empty);
                    continue;
                }

                kept.Add(inFence ? string.Empty : line);
            }

            yield return (name, kept.ToArray());
        }
    }

    private static List<string> RepoFiles(string root)
    {
        var result = new List<string>();
        void Walk(string directory)
        {
            foreach (var file in Directory.GetFiles(directory)) result.Add(Path.GetRelativePath(root, file).Replace('\\', '/'));
            foreach (var sub in Directory.GetDirectories(directory))
            {
                if (SkippedFolders.Contains(Path.GetFileName(sub), StringComparer.OrdinalIgnoreCase)) continue;
                Walk(sub);
            }
        }

        Walk(root);
        return result;
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "MarketplaceHub.sln"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
