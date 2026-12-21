using System.Text.RegularExpressions;

namespace MarketplaceHub.Application;

// What happened to a set of variants in one short sentence (owner, 22 Dec 2026: a problem row listed every variant with the
// marketplace's sentence and could not be read). The one place that words a variant list for an issue, a job summary or a
// notice: variants are grouped by their reason (ids, stock codes and numbers that differ per variant do not split a group),
// counted, and at most three stock codes are named. The full reason of every variant stays in the job's own variant list
// (integration.job_variant_results, İşi Aç).
public static partial class VariantIssueText
{
    public const int NamedCodes = 3;
    public const int NamedGroups = 2;
    private const int ReasonLength = 160;
    private const string AdviceMark = "Öneri: ";
    private const string RefusedMark = " Reddedilen: ";
    public const string OpenJob = "Varyant varyant nedenler İşi Aç'ta.";
    // n11's page of error messages: "Gönderilen ürün içeride mevcut bir ürün ile çakışmaktadır, ürün bazlı çakışan alanlar
    // revize edilerek tekrar gönderim sağlanabilir" (marketplace-docs n11.md).
    public const string AlreadyInCatalogAdvice = "Ayrı bir ürünse çakışan ürün bilgilerini değiştirip yeniden gönderin.";
    public const string ListingPendingCode = "HEPSIBURADA_LISTING_PENDING";
    public const string ListingPendingNext = "Satış listesinde görüldüklerinde yeniden gönderime alınırlar.";

    public sealed record Line(string Code, string? Reason);

    // Reason null: the marketplace gave none.
    public sealed record Group(string? Reason, string? Advice, IReadOnlyList<string> Codes);

    // A problem row: what happened, and what to do or where to look.
    public sealed record Row(string Headline, string? NextStep);

    // "A, B, C ve 29 tane daha"; count: how many there are when the list is not whole.
    public static string CodeList(IEnumerable<string> codes, int? count = null)
    {
        var all = codes.Select(code => code.Trim()).Where(code => code.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var shown = all.Take(NamedCodes).ToList();
        var rest = Math.Max(count ?? 0, all.Count) - shown.Count;
        return string.Join(", ", shown) + (rest > 0 ? $" ve {rest} tane daha" : "");
    }

    // The variants by reason, the largest group first.
    public static IReadOnlyList<Group> Groups(IEnumerable<Line> lines) =>
        [.. lines.Select(line => (line.Code, Read: Read(line)))
            .GroupBy(item => item.Read.Key, StringComparer.Ordinal)
            .Select(group => new Group(
                group.Any(item => item.Read.HeldAs is not null) ? AlreadyInCatalog([.. group.Select(item => item.Read.HeldAs!)]) : Common([.. group.Select(item => item.Read.Text)]),
                group.First().Read.Advice,
                [.. group.Select(item => item.Code)]))
            .OrderByDescending(group => group.Codes.Count)];

    // " Reddedilen: A, B, C ve 13 tane daha (reason); D (another reason)" after a job summary's own sentence; empty for none.
    public static string Refused(IEnumerable<Line> lines) => Listed(lines) is { Length: > 0 } text ? RefusedMark + text : string.Empty;

    // The same without its lead word.
    public static string Listed(IEnumerable<Line> lines)
    {
        var groups = Groups(lines);
        if (groups.Count == 0) return string.Empty;
        var text = string.Join("; ", groups.Take(NamedGroups).Select(group => $"{CodeList(group.Codes, group.Codes.Count)} ({ReasonText(group, groups.Count == 1)})"));
        var others = groups.Skip(NamedGroups).Sum(group => group.Codes.Count);
        return others > 0 ? $"{text}; {others} varyantta başka nedenler" : text;
    }

    // The problem row of a refused product send. total: the variants sent; unknown: those whose result is not known yet.
    // Only Turkish reasons are shown there (owner, 3 Dec 2026); any other is left to İşi Aç.
    public static Row RefusedRow(string platformName, string? modelCode, bool update, int total, int unknown, IReadOnlyList<Line> refused)
    {
        var groups = Groups(refused).Select(group => group with { Reason = RowReason(group.Reason) }).ToList();
        var all = refused.Count >= total;
        string what;
        if (total == 1) what = $"{refused[0].Code} varyantı{(update ? "nın güncellemesini" : "nı")} reddetti";
        else
        {
            var named = !all && refused.Count <= NamedCodes ? $" ({CodeList(refused.Select(line => line.Code))})" : "";
            var whom = string.IsNullOrWhiteSpace(modelCode) ? $"{total} varyantın" : $"{modelCode.Trim()} modelinin {total} varyantının";
            var part = (all, update) switch
            {
                (true, false) => "tamamını",
                (true, true) => "tamamında",
                (false, false) => $"{refused.Count} tanesini",
                _ => $"{refused.Count} tanesinde"
            };
            what = $"{whom} {part}{named} {(update ? "güncellemeyi " : "")}reddetti";
        }
        string reasons;
        if (groups.Count == 1) reasons = groups[0].Reason is { } only ? $": {only}" : "";
        else
        {
            reasons = ": " + string.Join("; ", groups.Take(NamedGroups).Select(group => $"{group.Codes.Count} varyant: {group.Reason ?? "nedeni İşi Aç'ta"}"))
                + (groups.Count > NamedGroups ? "; diğer nedenler İşi Aç'ta" : "");
        }
        var waiting = unknown > 0 ? $" {unknown} varyantın sonucu henüz bilinmiyor." : "";
        return new($"{platformName}, {what}{reasons}.{waiting}", groups.Count == 1 && groups[0].Advice is { } advice ? advice : OpenJob);
    }

    public static string ListingPending(int count, IEnumerable<string> codes) =>
        $"Hepsiburada'da {count} varyant onay bekliyor, satış listesinde henüz yok; fiyat ve stok gönderilmedi: {CodeList(codes, count)}.";

    // A text stored before 22 Dec 2026, read as the producers write it now: no stored row is rewritten. A text cut in the
    // middle keeps what is whole and says the rest is in İşi Aç. Any other text comes back as it is.
    public static string? Compact(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return stored;
        if (OldListingPending().Match(stored) is { Success: true } pending && int.TryParse(pending.Groups["count"].Value.Replace(".", "", StringComparison.Ordinal), out var waiting))
            return ListingPending(waiting, pending.Groups["codes"].Value.Split(", "));
        if (OldMissingStock().Match(stored) is { Success: true } missing && int.TryParse(missing.Groups["count"].Value, out var without))
            return $"{stored[..missing.Groups["codes"].Index]}{CodeList(missing.Groups["codes"].Value.Split(", "), without)}{stored[(missing.Index + missing.Length)..]}";
        var start = stored.IndexOf(RefusedMark, StringComparison.Ordinal);
        if (start < 0) return stored;
        var lines = new List<Line>();
        var at = start + RefusedMark.Length;
        var cut = false;
        while (true)
        {
            var item = ItemStart().Match(stored, at);
            if (!item.Success) return stored;
            var end = Closing(stored, at + item.Length - 1);
            if (end < 0) { cut = true; break; }
            lines.Add(new(item.Groups["code"].Value, stored[(at + item.Length)..end]));
            at = end + 1;
            if (!stored.AsSpan(at).StartsWith("; ")) break;
            if (CutInCode().IsMatch(stored[at..])) { cut = true; break; }
            at += 2;
        }
        if (lines.Count == 0) return stored;
        var tail = cut ? "" : stored[at..];
        if (OldRest().Match(tail) is { Success: true } rest) (cut, tail) = (true, tail[rest.Length..]);
        return $"{stored[..start]}{Refused(lines)}{(cut ? "; kalan varyantların nedeni İşi Aç'ta" : "")}{tail}";
    }

    private sealed record ReadReason(string Key, string Text, string? Advice, string? HeldAs);

    private static ReadReason Read(Line line)
    {
        var text = line.Reason?.Trim() ?? "";
        var answer = text.IndexOf("; Hepsiburada yanıtı:", StringComparison.Ordinal);
        if (answer > 0) text = text[..answer];
        // The error code that rides after the marketplace's sentence says nothing more; alone, it is all there is.
        var parts = text.Split("; ", StringSplitOptions.RemoveEmptyEntries);
        var worded = parts.Where(part => !CodeOnly().IsMatch(part)).ToList();
        if (worded.Count > 0) text = string.Join("; ", worded);
        if (HeldInCatalog().Match(text) is { Success: true } held) return new("N11_IN_CATALOG", text, AlreadyInCatalogAdvice, held.Groups["code"].Value);
        string? advice = null;
        var mark = text.IndexOf(AdviceMark, StringComparison.Ordinal);
        if (mark > 0) (text, advice) = (text[..mark].Trim(), text[(mark + AdviceMark.Length)..].Trim());
        var key = string.Join(' ', text.Split(' ').Select(token => token.Any(char.IsDigit) || token.Contains(line.Code, StringComparison.OrdinalIgnoreCase) ? "#" : token.ToLowerInvariant()));
        return new(key, text, advice, null);
    }

    // The reason the group shares: what differs from variant to variant is left out.
    private static string? Common(IReadOnlyList<string> texts)
    {
        var distinct = texts.Distinct(StringComparer.Ordinal).ToList();
        var text = distinct[0];
        if (distinct.Count > 1)
        {
            var tokens = distinct.Select(item => item.Split(' ')).ToList();
            text = string.Join(' ', tokens[0].Select((token, index) => tokens.All(item => string.Equals(item[index], token, StringComparison.OrdinalIgnoreCase)) ? token : "…"));
            text = RepeatedGap().Replace(text, "…");
            if (TrailingLabel().Replace(text, "") is { Length: > 0 } without) text = without;
        }
        return text.Length == 0 ? null : Shorten(text, ReasonLength);
    }

    private static string AlreadyInCatalog(IReadOnlyList<string> codes)
    {
        if (codes.Count == 1) return $"aynı ürün mağazada {codes[0]} stok koduyla zaten kayıtlı";
        var models = codes.Select(code => code.LastIndexOf('-') is > 0 and var dash ? code[..dash] : code).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return models.Count == 1 ? $"aynı ürünler mağazada {models[0]} stok kodlarıyla zaten kayıtlı"
            : $"aynı ürünler mağazada başka stok kodlarıyla zaten kayıtlı: {CodeList(codes)}";
    }

    private static string ReasonText(Group group, bool advise) => group.Reason is not { } reason ? "neden bildirilmedi"
        : advise && group.Advice is { } advice ? $"{reason.TrimEnd('.')}. {AdviceMark}{advice}" : reason;

    // On a row: Turkish only, without the marketplace's field code in front ("MEDIA: ") and the closing dot.
    private static string? RowReason(string? reason) =>
        reason is null || !OperationalProblemText.IsTurkish(reason) ? null : FieldCode().Replace(reason, "").TrimEnd('.', ' ');

    // At most length characters, cut between two words.
    public static string Shorten(string text, int length)
    {
        if (text.Length <= length) return text;
        var space = text.LastIndexOf(' ', length - 1);
        return text[..(space > length / 2 ? space : length - 1)].TrimEnd(' ', ',', ';', ':', '(') + "…";
    }

    // The bracket that closes the one at open; -1 when the text ends before it.
    private static int Closing(string text, int open)
    {
        var depth = 0;
        for (var index = open; index < text.Length; index++)
        {
            if (text[index] == '(') depth++;
            else if (text[index] == ')' && --depth == 0) return index;
        }
        return -1;
    }

    [GeneratedRegex(@"\G(?<code>[^\s(),;]+) \(", RegexOptions.CultureInvariant)]
    private static partial Regex ItemStart();
    [GeneratedRegex(@"^; [^\s(),;]*( \(?)?$", RegexOptions.CultureInvariant)]
    private static partial Regex CutInCode();
    [GeneratedRegex(@"^ … \+\d+", RegexOptions.CultureInvariant)]
    private static partial Regex OldRest();
    [GeneratedRegex(@"^[A-Z][A-Z0-9_]*_[A-Z0-9_]+$", RegexOptions.CultureInvariant)]
    private static partial Regex CodeOnly();
    [GeneratedRegex(@"^[A-Z][A-Z_]{2,}: ", RegexOptions.CultureInvariant)]
    private static partial Regex FieldCode();
    [GeneratedRegex(@"nolu katalog id .*mağaza ürün kodu ve (?<code>\S+) seller stock kodu ile ürün listenizde mevcuttur", RegexOptions.CultureInvariant)]
    private static partial Regex HeldInCatalog();
    [GeneratedRegex(@"…( …)+", RegexOptions.CultureInvariant)]
    private static partial Regex RepeatedGap();
    [GeneratedRegex(@"\s*[^\s:.]+: …$", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingLabel();
    [GeneratedRegex(@"^Hepsiburada: (?<count>[\d.]+) varyant onay bekliyor \([^)]*\); fiyat ve stok gönderilmedi: (?<codes>.+?)\.?$", RegexOptions.CultureInvariant)]
    private static partial Regex OldListingPending();
    [GeneratedRegex(@"MAIN stok kaydı olmayan (?<count>\d+) aktif teklif fiyat-stok gönderimine alınmadı: (?<codes>[^\s,]+(, [^\s,…]+){3,})(, …)?(?=\. |$)", RegexOptions.CultureInvariant)]
    private static partial Regex OldMissingStock();
}
