using System.Text;

namespace MarketplaceHub.Application.Tests.Contracts;

// Where a golden's expected text lives (golden diet, 18 Dec 2026). A golden is named by its path under Fixtures/ ending in
// ".golden.json", the name the tests and MARKETPLACEHUB_UPDATE_GOLDENS use, and is stored in exactly one of two forms
// beside it: "<name>.golden.json", the full text, or "<name>.golden.delta", the line operations that rebuild the full text
// from a base golden in the same folder and its own earlier lines (GoldenDelta). A base is itself stored without a base,
// so a delta is one step from its text. Read returns the full text either way; the comparison never sees the form.
//
// Write (a deliberate re-record) keeps the smaller form: a delta when it saves at least a fifth of the lines, else the
// full text; a golden other deltas build on is re-recorded with those deltas re-encoded first from their own unchanged
// text, so they keep rebuilding exactly what they rebuilt before. Compact (MARKETPLACEHUB_COMPACT_GOLDENS=1,
// GoldenStoreTests) picks the bases of a folder anew; it never changes an expected text, only how it is stored.
internal static class GoldenStore
{
    public const string FullSuffix = ".golden.json";
    public const string DeltaSuffix = ".golden.delta";

    public enum Form { None, Full, Delta }

    public static string DeltaPathOf(string fullPath) => fullPath[..^FullSuffix.Length] + DeltaSuffix;

    private static string FullPath(string root, string goldenPath)
    {
        if (!goldenPath.EndsWith(FullSuffix, StringComparison.Ordinal)) throw new ArgumentException($"A golden is named by its path ending in {FullSuffix}: {goldenPath}");
        return Path.Combine(root, goldenPath.Replace('/', Path.DirectorySeparatorChar));
    }

    // The stored form of a golden under root. Both forms at once is an error: one of them is a leftover.
    public static Form FormOf(string root, string goldenPath)
    {
        var full = FullPath(root, goldenPath);
        var (hasFull, hasDelta) = (File.Exists(full), File.Exists(DeltaPathOf(full)));
        if (hasFull && hasDelta) throw new InvalidDataException($"Golden {goldenPath} is stored twice, as {Path.GetFileName(full)} and as {Path.GetFileName(DeltaPathOf(full))}: delete the stale one.");
        return hasFull ? Form.Full : hasDelta ? Form.Delta : Form.None;
    }

    // The expected text of a golden: the files are read under dataRoot (the test output's copy), in the form the golden has
    // under formRoot (the source folder, when it is there: a build never deletes the output copy of a form that was replaced).
    public static string? Read(string dataRoot, string formRoot, string goldenPath) => Read(dataRoot, formRoot, goldenPath, allowBase: true);

    private static string? Read(string dataRoot, string formRoot, string goldenPath, bool allowBase)
    {
        var form = FormOf(formRoot, goldenPath);
        if (form == Form.None && !string.Equals(formRoot, dataRoot, StringComparison.Ordinal)) form = FormOf(dataRoot, goldenPath);
        var full = FullPath(dataRoot, goldenPath);
        switch (form)
        {
            case Form.Full when !File.Exists(full):
            case Form.Delta when !File.Exists(DeltaPathOf(full)):
                return null;
            case Form.Full:
                return Normalize(File.ReadAllText(full, Encoding.UTF8));
            case Form.Delta:
                var delta = Normalize(File.ReadAllText(DeltaPathOf(full), Encoding.UTF8));
                var baseName = GoldenDelta.BaseOf(delta);
                string? baseText = null;
                if (baseName is not null)
                {
                    if (!allowBase) throw new InvalidDataException($"Golden {goldenPath} is a base of another golden, so it may not have a base itself (it names {baseName}).");
                    var basePath = SiblingPath(goldenPath, baseName);
                    baseText = Read(dataRoot, formRoot, basePath, allowBase: false)
                        ?? throw new InvalidDataException($"Golden {goldenPath} is stored as changes to {basePath}, which is missing.");
                }
                try
                {
                    return GoldenDelta.Decode(delta, baseText);
                }
                catch (InvalidDataException exception)
                {
                    throw new InvalidDataException($"Golden {goldenPath} ({Path.GetFileName(DeltaPathOf(full))}) does not rebuild: {exception.Message}", exception);
                }
            default:
                return null;
        }
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string SiblingPath(string goldenPath, string name)
    {
        if (!name.EndsWith(FullSuffix, StringComparison.Ordinal) || name.Contains('/', StringComparison.Ordinal) || name.Contains('\\', StringComparison.Ordinal))
            throw new InvalidDataException($"A base is a golden in the same folder, named by its file name ending in {FullSuffix}: {name}");
        var slash = goldenPath.LastIndexOf('/');
        return slash < 0 ? name : goldenPath[..(slash + 1)] + name;
    }

    // Every golden under root: its name and its stored file (one per golden).
    public static IReadOnlyList<(string GoldenPath, string StoredFile)> List(string root)
    {
        var result = new List<(string, string)>();
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.EndsWith(FullSuffix, StringComparison.Ordinal)) result.Add((relative, file));
            else if (relative.EndsWith(DeltaSuffix, StringComparison.Ordinal)) result.Add((relative[..^DeltaSuffix.Length] + FullSuffix, file));
        }
        return [.. result.OrderBy(entry => entry.Item1, StringComparer.Ordinal)];
    }

    // Every golden under root with its expected text.
    public static IReadOnlyList<(string GoldenPath, string Text)> All(string root) =>
        [.. List(root).Select(entry => entry.GoldenPath).Distinct(StringComparer.Ordinal).Select(path => (path, Read(root, root, path)!))];

    // Re-records a golden under root (the source Fixtures folder). Returns the account of what changed, or null when the
    // stored golden already reads text.
    public static string? Write(string root, string goldenPath, string text)
    {
        var current = Read(root, root, goldenPath);
        if (string.Equals(current, text, StringComparison.Ordinal)) return null;
        var full = FullPath(root, goldenPath);
        var name = Path.GetFileName(full);
        // The deltas built on this golden, with the text each rebuilds now (from the golden before this write).
        var dependants = Dependants(root, goldenPath).Select(path => (Path: path, Text: Read(root, root, path)!)).ToList();
        string? baseName = null;
        string? baseText = null;
        if (FormOf(root, goldenPath) == Form.Delta && GoldenDelta.BaseOf(Normalize(File.ReadAllText(DeltaPathOf(full), Encoding.UTF8))) is { } named && dependants.Count == 0)
        {
            baseName = named;
            baseText = Read(root, root, SiblingPath(goldenPath, named));
        }
        Store(full, text, baseName, baseText);
        foreach (var dependant in dependants)
            Store(FullPath(root, dependant.Path), dependant.Text, name, text);
        var account = current is null ? $"new golden, {GoldenDelta.LineCount(text)} lines" : GoldenDelta.Describe(current, text);
        if (dependants.Count > 0) account += $"\n{dependants.Count} golden(s) stored as changes to it were re-encoded, their texts unchanged: {string.Join(", ", dependants.Select(entry => entry.Path))}";
        return account;
    }

    // The goldens in the same folder whose delta names this golden as its base.
    private static List<string> Dependants(string root, string goldenPath)
    {
        var full = FullPath(root, goldenPath);
        var directory = Path.GetDirectoryName(full)!;
        if (!Directory.Exists(directory)) return [];
        var name = Path.GetFileName(full);
        var folder = goldenPath.Contains('/', StringComparison.Ordinal) ? goldenPath[..(goldenPath.LastIndexOf('/') + 1)] : "";
        return [.. Directory.EnumerateFiles(directory, "*" + DeltaSuffix)
            .Where(file => string.Equals(GoldenDelta.BaseOf(Normalize(File.ReadAllText(file, Encoding.UTF8))), name, StringComparison.Ordinal))
            .Select(file => folder + Path.GetFileName(file)[..^DeltaSuffix.Length] + FullSuffix)
            .Order(StringComparer.Ordinal)];
    }

    // Stores text at fullPath in the smaller form: as changes to the named base (when given), as changes to itself, or in
    // full when neither saves a fifth of the lines. Returns the stored line count.
    public static int Store(string fullPath, string text, string? baseName, string? baseText)
    {
        var lines = GoldenDelta.LineCount(text);
        string? best = null;
        if (baseName is not null) best = GoldenDelta.Encode(text, baseName, baseText);
        var self = GoldenDelta.Encode(text, null, null);
        if (best is null || (self is not null && GoldenDelta.LineCount(self) < GoldenDelta.LineCount(best))) best = self;
        var deltaPath = DeltaPathOf(fullPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        if (best is not null && GoldenDelta.LineCount(best) * 5 <= lines * 4)
        {
            File.WriteAllText(deltaPath, best, new UTF8Encoding(false));
            if (File.Exists(fullPath)) File.Delete(fullPath);
            return GoldenDelta.LineCount(best);
        }
        File.WriteAllText(fullPath, text, new UTF8Encoding(false));
        if (File.Exists(deltaPath)) File.Delete(deltaPath);
        return lines;
    }

    public sealed record CompactionResult(int Goldens, int LinesBefore, int LinesAfter, int Bases, int OnABase, int OnItself, int Full);

    // Stores every golden under root in its smallest form, choosing per folder which goldens serve as bases: a greedy
    // pick of the golden that saves the most lines over the others (their edit distance to it against their own smallest
    // form), repeated while one saves at least 20 lines. Every expected text is read back and compared before it returns.
    public static CompactionResult Compact(string root)
    {
        var goldens = All(root);
        var before = List(root).Sum(entry => GoldenDelta.LineCount(File.ReadAllText(entry.StoredFile)));
        var bases = 0;
        foreach (var folder in goldens.GroupBy(entry => entry.GoldenPath.Contains('/', StringComparison.Ordinal) ? entry.GoldenPath[..entry.GoldenPath.LastIndexOf('/')] : ""))
        {
            var items = folder.ToList();
            var lines = items.Select(item => item.Text.Split('\n')).ToArray();
            var ids = new Dictionary<string, int>(StringComparer.Ordinal);
            var interned = lines.Select(text => text.Select(line => ids.TryGetValue(line, out var id) ? id : ids[line] = ids.Count).ToArray()).ToArray();
            var own = items.Select(item => GoldenDelta.Encode(item.Text, null, null) is { } self ? Math.Min(GoldenDelta.LineCount(self), GoldenDelta.LineCount(item.Text)) : GoldenDelta.LineCount(item.Text)).ToArray();
            var cost = (int[])own.Clone();
            var role = new int[items.Count]; // -1 none, -2 base, else index of its base
            Array.Fill(role, -1);
            var distance = new int?[items.Count, items.Count];
            for (var f = 0; f < items.Count; f++)
                for (var g = 0; g < items.Count; g++)
                {
                    if (f == g || interned[f].Length > 2 * interned[g].Length || interned[g].Length > 2 * interned[f].Length) continue;
                    var script = LineDiff.Script(interned[g], 0, interned[g].Length, interned[f], 0, interned[f].Length, Math.Min(own[f], 3000));
                    if (script is not null) distance[f, g] = script.Count(edit => edit.Kind != '=');
                }
            while (true)
            {
                var (pick, gain) = (-1, 0);
                for (var g = 0; g < items.Count; g++)
                {
                    if (role[g] >= 0) continue;
                    var total = 0;
                    for (var f = 0; f < items.Count; f++)
                        if (f != g && role[f] != -2 && distance[f, g] is { } d && d < cost[f]) total += cost[f] - d;
                    if (total > gain) (pick, gain) = (g, total);
                }
                if (pick < 0 || gain < 20) break;
                role[pick] = -2;
                for (var f = 0; f < items.Count; f++)
                    if (f != pick && role[f] != -2 && distance[f, pick] is { } d && d < cost[f]) { cost[f] = d; role[f] = pick; }
            }
            for (var index = 0; index < items.Count; index++)
            {
                var full = FullPath(root, items[index].GoldenPath);
                var basePick = role[index] >= 0 ? role[index] : -1;
                Store(full, items[index].Text, basePick >= 0 ? Path.GetFileName(FullPath(root, items[basePick].GoldenPath)) : null, basePick >= 0 ? items[basePick].Text : null);
            }
            bases += role.Count(value => value == -2);
        }
        foreach (var (path, text) in goldens)
            if (!string.Equals(Read(root, root, path), text, StringComparison.Ordinal)) throw new InvalidOperationException($"Compaction changed the text of {path}.");
        var stored = List(root);
        var after = stored.Sum(entry => GoldenDelta.LineCount(File.ReadAllText(entry.StoredFile)));
        var deltas = stored.Where(entry => entry.StoredFile.EndsWith(DeltaSuffix, StringComparison.Ordinal)).Select(entry => GoldenDelta.BaseOf(File.ReadAllText(entry.StoredFile))).ToList();
        return new(goldens.Count, before, after, bases, deltas.Count(name => name is not null), deltas.Count(name => name is null), stored.Count - deltas.Count);
    }
}
