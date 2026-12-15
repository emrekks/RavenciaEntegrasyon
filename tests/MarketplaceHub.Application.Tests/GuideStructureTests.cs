using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The İşleyiş Kılavuzu is an entry file (overview and table of contents) and one file per chapter under docs/kilavuz/.
// These tests keep that shape: a chapter file is named and titled by its number, the entry lists every chapter and every
// section, and every relative link and anchor of the lasting documents leads somewhere.
public sealed partial class GuideStructureTests
{
    [GeneratedRegex(@"(?<!\!)\[(?<text>[^\]\[]*)\]\((?<target>[^)\s]+)\)")]
    private static partial Regex LinkRegex();

    [GeneratedRegex("`[^`]*`")]
    private static partial Regex InlineCodeRegex();

    [GeneratedRegex(@"^(?<number>\d+)\. ")]
    private static partial Regex ChapterTitleRegex();

    [GeneratedRegex(@"^\s*- \[(?<text>[^\]]+)\]\((?<target>[^)]+)\)$")]
    private static partial Regex ContentsLineRegex();

    [Fact]
    public void A_chapter_file_is_named_by_its_number_and_opens_with_the_way_back_and_its_own_title()
    {
        var parts = GuideDocument.Parts();
        Assert.True(parts.Count >= 10, $"{GuideDocument.PartsFolder} holds {parts.Count} chapter files; the guide has ten chapters.");
        var chapters = new List<int>();
        foreach (var part in parts)
        {
            var name = Path.GetFileName(part);
            Assert.True(GuideDocument.IsPartName(name, out var chapter),
                $"{part}: a chapter file is named NN-konu.md in lower-case ASCII (two digits, words joined by '-'), so links to it stay valid on every system.");
            chapters.Add(chapter);

            var lines = GuideDocument.Read(part).Split('\n');
            Assert.True(lines[0] == $"[İşleyiş Kılavuzu](../ISLEYIS-KILAVUZU.md) › Bölüm {chapter}" && lines[1].Length == 0,
                $"{part}: the first line is the way back to the entry, \"[İşleyiş Kılavuzu](../ISLEYIS-KILAVUZU.md) › Bölüm {chapter}\", then an empty line.");
            var headings = GuideDocument.Headings(lines);
            var titles = headings.Where(heading => heading.Level == 1).ToList();
            Assert.True(titles.Count == 1 && titles[0].Line == 2 && titles[0].Title.StartsWith($"{chapter}. ", StringComparison.Ordinal),
                $"{part}: exactly one level-1 heading, on the third line, \"# {chapter}. …\" (the file's number is its chapter's number).");
            var strays = headings.Where(heading => heading.Level == 2 && !heading.Title.StartsWith($"{chapter}.", StringComparison.Ordinal)).Select(heading => heading.Title).ToList();
            Assert.True(strays.Count == 0, $"{part}: a section of chapter {chapter} is numbered {chapter}.N; these are not: {string.Join("; ", strays)}");
        }

        Assert.True(chapters.SequenceEqual(Enumerable.Range(1, chapters.Count)), $"Chapter files are numbered 01, 02, … without a gap or a repeat; found {string.Join(", ", chapters)}.");
    }

    [Fact]
    public void The_entry_lists_every_chapter_and_every_section_in_order()
    {
        var expected = new List<string>();
        foreach (var part in GuideDocument.Parts())
        {
            var file = "kilavuz/" + Path.GetFileName(part);
            foreach (var heading in GuideDocument.Headings(GuideDocument.Read(part).Split('\n')).Where(heading => heading.Level <= 2))
                expected.Add(heading.Level == 1 ? $"- [{heading.Title}]({file})" : $"  - [{heading.Title}]({file}#{Slug(heading.Title)})");
        }

        var entry = GuideDocument.Entry().Split('\n');
        var start = Array.IndexOf(entry, "## İçindekiler");
        Assert.True(start >= 0, $"{GuideDocument.EntryPath} has no \"## İçindekiler\" heading.");
        var listed = entry.Skip(start + 1).TakeWhile(line => !line.StartsWith('#') && line != "---")
            .Where(line => ContentsLineRegex().IsMatch(line) && line.Contains("](kilavuz/", StringComparison.Ordinal))
            .ToList();

        var missing = expected.Select(Fold).Except(listed.Select(Fold), StringComparer.Ordinal).ToList();
        var extra = listed.Select(Fold).Except(expected.Select(Fold), StringComparer.Ordinal).ToList();
        Assert.True(missing.Count == 0 && extra.Count == 0,
            $"The contents of {GuideDocument.EntryPath} and the headings of {GuideDocument.PartsFolder}/ disagree; update the contents list (a chapter's \"# N. Title\" and each \"## N.M Title\").\n"
            + $"Missing from the contents:\n{string.Join('\n', missing)}\nListed but no such heading:\n{string.Join('\n', extra)}");
        Assert.True(expected.Select(Fold).SequenceEqual(listed.Select(Fold), StringComparer.Ordinal), $"The contents of {GuideDocument.EntryPath} list the right lines in another order than the chapters have them.");
    }

    [Fact]
    public void The_entry_stays_an_index()
    {
        // The chapters hold the rules; the entry holds how to read the guide, the contents and the one-page overview.
        var lines = GuideDocument.Entry().Split('\n');
        var headings = GuideDocument.Headings(lines).Select(heading => $"{new string('#', heading.Level)} {heading.Title}").ToList();
        Assert.Equal(
            ["# Ravencia Marketplace Hub — İşleyiş Kılavuzu", "## Bu kılavuz nasıl okunur", "## İçindekiler", "## Panel bir bakışta"],
            headings);
        Assert.True(lines.Length <= 250, $"{GuideDocument.EntryPath} has grown to {lines.Length} lines; a rule belongs in its chapter under {GuideDocument.PartsFolder}/.");
    }

    [Fact]
    public void Every_relative_link_of_the_lasting_documents_leads_to_a_file_and_a_heading()
    {
        var root = TestRepository.Root();
        var documents = Directory.GetFiles(Path.Combine(root, "docs"), "*.md", SearchOption.TopDirectoryOnly)
            .Concat(Directory.GetFiles(Path.Combine(root, "docs", "kilavuz"), "*.md", SearchOption.TopDirectoryOnly))
            .Append(Path.Combine(root, "README.md"))
            .Select(file => Path.GetRelativePath(root, file).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)
            .ToList();
        var anchors = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var problems = new List<string>();
        var checkedCount = 0;

        foreach (var document in documents)
        {
            var lines = GuideDocument.Read(document).Split('\n');
            var inFence = false;
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    inFence = !inFence;
                    continue;
                }

                if (inFence) continue;
                foreach (Match link in LinkRegex().Matches(InlineCodeRegex().Replace(lines[i], string.Empty)))
                {
                    var target = link.Groups["target"].Value;
                    if (target.Contains("://", StringComparison.Ordinal) || target.StartsWith("mailto:", StringComparison.Ordinal)) continue;
                    checkedCount++;
                    var hash = target.IndexOf('#', StringComparison.Ordinal);
                    var filePart = hash < 0 ? target : target[..hash];
                    var anchor = hash < 0 ? null : Uri.UnescapeDataString(target[(hash + 1)..]);
                    var resolved = filePart.Length == 0 ? document : Normalize(Combine(document, Uri.UnescapeDataString(filePart)));
                    if (resolved is null || !(File.Exists(Path.Combine(root, resolved)) || Directory.Exists(Path.Combine(root, resolved))))
                    {
                        problems.Add($"{document}:{i + 1} [{link.Groups["text"].Value}]({target}) → no such file");
                        continue;
                    }

                    if (anchor is null || !resolved.EndsWith(".md", StringComparison.Ordinal)) continue;
                    if (!anchors.TryGetValue(resolved, out var known)) anchors[resolved] = known = Anchors(GuideDocument.Read(resolved).Split('\n'));
                    if (!known.Contains(Fold(anchor))) problems.Add($"{document}:{i + 1} [{link.Groups["text"].Value}]({target}) → {resolved} has no heading with that anchor");
                }
            }
        }

        Assert.True(checkedCount > 70, $"The link check found only {checkedCount} links; the pattern may be broken.");
        Assert.True(problems.Count == 0, "Broken links (fix the link, or the heading it points at):\n" + string.Join('\n', problems));
    }

    [Theory]
    [InlineData("6.3 İş kuyruğu (`integration.jobs`)", "63-iş-kuyruğu-integrationjobs")]
    [InlineData("2.5 Pazaryerine yazma: kapılar", "25-pazaryerine-yazma-kapılar")]
    [InlineData("2.13 Ortak referans deposu (ARC-010, faz 1)", "213-ortak-referans-deposu-arc-010-faz-1")]
    [InlineData("6.4.1 İşleri kim çalıştırır: işleyiciler (ISLEYICI-9, son durum 17 Kas 2026)", "641-işleri-kim-çalıştırır-işleyiciler-isleyici-9-son-durum-17-kas-2026")]
    public void A_heading_anchor_is_the_one_the_markdown_viewer_makes(string heading, string anchor) =>
        Assert.Equal(Fold(anchor), Fold(Slug(heading)));

    // The anchor a markdown viewer (GitHub) gives a heading: lower case, punctuation dropped, spaces to hyphens.
    internal static string Slug(string heading)
    {
        var builder = new StringBuilder();
        foreach (var rune in heading.ToLowerInvariant().EnumerateRunes())
        {
            if (rune.Value == ' ') builder.Append('-');
            else if (rune.Value is '-' or '_' || Rune.IsLetterOrDigit(rune) || Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark)
                builder.Append(rune.ToString());
        }

        return builder.ToString();
    }

    // Lower-casing "İ" differs between runtimes and viewers (i, i + combining dot, or İ itself); both sides of a comparison
    // are folded to a plain i so the check gives the same answer on every machine.
    private static string Fold(string value) =>
        value.Replace("İ", "i", StringComparison.Ordinal).ToLowerInvariant().Replace("̇", string.Empty, StringComparison.Ordinal);

    private static HashSet<string> Anchors(string[] lines)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var heading in GuideDocument.Headings(lines))
        {
            var slug = Fold(Slug(heading.Title));
            var count = seen.GetValueOrDefault(slug);
            seen[slug] = count + 1;
            result.Add(count == 0 ? slug : $"{slug}-{count}");
        }

        return result;
    }

    private static string Combine(string document, string relative)
    {
        var folder = document.Contains('/', StringComparison.Ordinal) ? document[..document.LastIndexOf('/')] : string.Empty;
        return folder.Length == 0 ? relative : folder + "/" + relative;
    }

    // Resolves "." and ".." by hand: the answer must not depend on the machine's path rules. Null when it leaves the repository.
    private static string? Normalize(string path)
    {
        var stack = new List<string>();
        foreach (var segment in path.Split('/'))
        {
            if (segment is "" or ".") continue;
            if (segment == "..")
            {
                if (stack.Count == 0) return null;
                stack.RemoveAt(stack.Count - 1);
                continue;
            }

            stack.Add(segment);
        }

        return string.Join('/', stack);
    }
}
