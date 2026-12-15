using System.Text;
using System.Text.RegularExpressions;

namespace MarketplaceHub.Application.Tests;

// The İşleyiş Kılavuzu as the tests read it: docs/ISLEYIS-KILAVUZU.md is the entry (overview and table of contents), each
// numbered chapter is its own file docs/kilavuz/NN-konu.md, whose first heading is "# N. Title" and whose sections are
// "## N.M Title". A test names a section by its number ("6.11"), so it keeps reading the same text when a chapter file is
// renamed. Text is returned with \n line ends whatever the checkout wrote.
internal static partial class GuideDocument
{
    public const string EntryPath = "docs/ISLEYIS-KILAVUZU.md";
    public const string PartsFolder = "docs/kilavuz";

    [GeneratedRegex(@"^(?<number>\d{2})-[a-z0-9]+(?:-[a-z0-9]+)*\.md$")]
    private static partial Regex PartNameRegex();

    [GeneratedRegex(@"^(?<marks>#{1,6}) (?<title>.+)$")]
    private static partial Regex HeadingRegex();

    public sealed record Heading(int Level, string Title, int Line);

    public static string Entry() => Read(EntryPath);

    // Repository-relative paths of the chapter files, in chapter order.
    public static IReadOnlyList<string> Parts()
    {
        var folder = Path.Combine(TestRepository.Root(), "docs", "kilavuz");
        return Directory.GetFiles(folder, "*.md", SearchOption.TopDirectoryOnly)
            .Select(file => PartsFolder + "/" + Path.GetFileName(file))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    public static bool IsPartName(string fileName, out int chapter)
    {
        var match = PartNameRegex().Match(fileName);
        chapter = match.Success ? int.Parse(match.Groups["number"].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
        return match.Success;
    }

    // The entry and every chapter, as one text: for a check that does not care where in the guide a line stands.
    public static string AllText() => string.Join('\n', new[] { EntryPath }.Concat(Parts()).Select(Read));

    // The chapter file of a section number: "6.11" and "6" both live in docs/kilavuz/06-….md.
    public static string PartOf(string section)
    {
        var chapter = int.Parse(section.Split('.')[0], System.Globalization.CultureInfo.InvariantCulture);
        var found = Parts().Where(part => IsPartName(Path.GetFileName(part), out var number) && number == chapter).ToList();
        return found.Count == 1
            ? found[0]
            : throw new InvalidOperationException($"{PartsFolder} has {found.Count} files for chapter {chapter}; expected exactly one named {chapter:00}-konu.md.");
    }

    // The text of one numbered section: from its heading to the next heading of the same or a higher level.
    public static string Section(string number)
    {
        var part = PartOf(number);
        var lines = Read(part).Split('\n');
        var headings = Headings(lines);
        var start = headings.FirstOrDefault(heading => heading.Title.StartsWith(number + " ", StringComparison.Ordinal) || heading.Title.StartsWith(number + ". ", StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"{part} has no heading that starts with \"{number} \"; the section was renamed or moved (update the test's section number).");
        var end = headings.FirstOrDefault(heading => heading.Line > start.Line && heading.Level <= start.Level)?.Line ?? lines.Length;
        return string.Join('\n', lines[start.Line..end]);
    }

    // Markdown headings outside code fences, with their zero-based line.
    public static IReadOnlyList<Heading> Headings(string[] lines)
    {
        var result = new List<Heading>();
        var inFence = false;
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }

            if (inFence) continue;
            var match = HeadingRegex().Match(lines[i]);
            if (match.Success) result.Add(new Heading(match.Groups["marks"].Length, match.Groups["title"].Value.Trim(), i));
        }

        return result;
    }

    // The cells of every table row of a text whose first cell satisfies the filter (the header and the |---| line included
    // when they do). Cells are trimmed; an escaped pipe is not used in the guide.
    public static IReadOnlyList<string[]> TableRows(string text) =>
        text.Split('\n')
            .Where(line => line.StartsWith('|') && line.TrimEnd().EndsWith('|'))
            .Select(line => line.Trim().Trim('|').Split('|').Select(cell => cell.Trim()).ToArray())
            .Where(cells => !cells.All(cell => cell.Length > 0 && cell.All(character => character is '-' or ':')))
            .ToList();

    // Wrapped prose as one line, so a sentence can be matched wherever the guide breaks it.
    public static string Unwrapped(string text) => WhitespaceRegex().Replace(text, " ");

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    public static string Read(string repositoryPath) =>
        File.ReadAllText(Path.Combine(TestRepository.Root(), repositoryPath.Replace('/', Path.DirectorySeparatorChar)), Encoding.UTF8).Replace("\r\n", "\n", StringComparison.Ordinal);
}
