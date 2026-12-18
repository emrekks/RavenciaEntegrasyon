using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MarketplaceHub.Application.Tests.Contracts;

// Golden diet (independent score Y1, 18 Dec 2026): a golden is a long JSON text whose lines repeat, across the scenarios of
// one file (eighteen invoice rows that differ in an id and a status) and across files (one product-job golden per
// marketplace and outcome, 3,800 lines each, nearly all of it the same seeded catalogue). A "<name>.golden.delta" file keeps
// such a golden as line operations that rebuild its exact text, byte for byte, from a base golden in the same folder and
// from its own earlier lines; GoldenStore rebuilds it before the comparison, so a test compares the very same text as
// before and fails on the very same change. One operation per line, readable as a diff:
//   =N [path]      copies the next N lines of the source (path names where the next change lands, a comment)
//   ~text          replaces the next source line with text
//   -text          drops the next source line, which must read text
//   +text          inserts text
//   @ L-M ["a"→"b"] [path]  the next lines come from lines L..M of this golden itself (a scenario like an earlier one),
//                  with every "a" in them read as "b"; once line M is used the source is the base again
// The source is the base golden named in the header line, or nothing (a golden that only refers to itself).
internal static partial class GoldenDelta
{
    public const string Header = "# golden-delta (Contracts/GoldenDelta.cs)";
    private const string BaseMarker = " base: ";
    // A block is matched against at most this many earlier blocks that open with the same line.
    private const int Candidates = 40;
    private const int MinBlockLines = 4;
    // A hunk of new lines this long is searched for blocks like earlier ones; shorter ones stay plain insertions.
    private const int MinSelfSearchLines = 8;
    // Myers keeps O(D²) numbers: a base further away than this is not a base.
    private const int MaxBaseEdits = 3000;

    private static readonly JsonSerializerOptions SwapText = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // The base golden a delta names (a file name in the same folder), or null.
    public static string? BaseOf(string deltaText)
    {
        var end = deltaText.IndexOf('\n', StringComparison.Ordinal);
        var header = end < 0 ? deltaText : deltaText[..end];
        if (!header.StartsWith(Header, StringComparison.Ordinal)) throw new InvalidDataException($"A golden delta starts with \"{Header}\".");
        var at = header.IndexOf(BaseMarker, StringComparison.Ordinal);
        return at < 0 ? null : header[(at + BaseMarker.Length)..].Trim();
    }

    // The lines of a text as the store counts them: a final newline ends the last line, it does not start another.
    public static int LineCount(string text)
    {
        if (text.Length == 0) return 0;
        var count = 1;
        foreach (var c in text) if (c == '\n') count++;
        return text[^1] == '\n' ? count - 1 : count;
    }

    public static string Decode(string deltaText, string? baseText)
    {
        var lines = deltaText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var baseName = BaseOf(deltaText);
        if ((baseName is null) != (baseText is null)) throw new InvalidDataException(baseName is null ? "This delta names no base, yet a base was given." : $"The base {baseName} is missing.");
        var source = new Source(baseText?.Split('\n'));
        for (var index = 1; index < lines.Length; index++)
        {
            var line = lines[index];
            if (line.Length == 0)
            {
                if (index == lines.Length - 1) break;
                throw new InvalidDataException($"Delta line {index + 1} is empty.");
            }
            try
            {
                source.Apply(line);
            }
            catch (InvalidDataException exception)
            {
                throw new InvalidDataException($"Delta line {index + 1} ({Shorten(line)}): {exception.Message}", exception);
            }
        }
        return source.Finish();
    }

    private static string Shorten(string line) => line.Length <= 80 ? line : line[..77] + "...";

    private sealed class Source(string[]? baseLines)
    {
        private readonly List<string> output = [];
        private int baseCursor;
        private int selfCursor = -1;
        private int selfEnd = -1;
        private string? from;
        private string? to;

        public void Apply(string line)
        {
            var rest = line[1..];
            switch (line[0])
            {
                case '=':
                    for (var count = LeadingNumber(rest); count > 0; count--) output.Add(Next());
                    break;
                case '~':
                    Next();
                    output.Add(rest);
                    break;
                case '-':
                    var dropped = Next();
                    if (!string.Equals(dropped, rest, StringComparison.Ordinal)) throw new InvalidDataException($"the source line reads {Shorten(dropped)}");
                    break;
                case '+':
                    output.Add(rest);
                    break;
                case '@':
                    OpenSelf(rest);
                    break;
                default:
                    throw new InvalidDataException("unknown operation");
            }
        }

        private void OpenSelf(string rest)
        {
            if (selfCursor >= 0) throw new InvalidDataException("an earlier @ range is still open");
            var match = SelfRange().Match(rest);
            if (!match.Success) throw new InvalidDataException("expected \"@ L-M\"");
            var first = int.Parse(match.Groups["first"].Value, CultureInfo.InvariantCulture);
            var last = int.Parse(match.Groups["last"].Value, CultureInfo.InvariantCulture);
            if (first < 1 || last < first || last > output.Count) throw new InvalidDataException($"lines {first}-{last} are not all written yet ({output.Count} are)");
            (from, to) = match.Groups["from"].Success
                ? (JsonSerializer.Deserialize<string>(match.Groups["from"].Value), JsonSerializer.Deserialize<string>(match.Groups["to"].Value))
                : (null, null);
            if (from is { Length: 0 }) throw new InvalidDataException("an empty text cannot be swapped");
            selfCursor = first - 1;
            selfEnd = last;
        }

        private string Next()
        {
            if (selfCursor >= 0)
            {
                var line = output[selfCursor++];
                if (from is not null) line = line.Replace(from, to, StringComparison.Ordinal);
                if (selfCursor == selfEnd) selfCursor = selfEnd = -1;
                return line;
            }
            if (baseLines is null || baseCursor >= baseLines.Length) throw new InvalidDataException("the base has no more lines");
            return baseLines[baseCursor++];
        }

        public string Finish()
        {
            if (selfCursor >= 0) throw new InvalidDataException($"the @ range ends at line {selfEnd}, it was not read to its end");
            if (baseLines is not null && baseCursor != baseLines.Length) throw new InvalidDataException($"the base has {baseLines.Length} lines, the delta used {baseCursor}");
            return string.Join('\n', output);
        }
    }

    private static int LeadingNumber(string text)
    {
        var digits = 0;
        while (digits < text.Length && char.IsAsciiDigit(text[digits])) digits++;
        if (digits == 0) throw new InvalidDataException("\"=\" takes a line count");
        return int.Parse(text.AsSpan(0, digits), CultureInfo.InvariantCulture);
    }

    [GeneratedRegex("^ (?<first>[0-9]+)-(?<last>[0-9]+)(?: (?<from>\"(?:[^\"\\\\]|\\\\.)*\")→(?<to>\"(?:[^\"\\\\]|\\\\.)*\"))?(?:  .*)?$")]
    private static partial Regex SelfRange();

    // The delta that rebuilds target from base (a golden in the same folder, named baseName) and its own earlier lines, or
    // with no base from its own lines only. Null when the base is too far from the target to be worth naming.
    public static string? Encode(string target, string? baseName, string? baseText)
    {
        if ((baseName is null) != (baseText is null)) throw new ArgumentException("A base needs both its name and its text.");
        var encoder = new Encoder(target.Split('\n'), baseText?.Split('\n'));
        if (!encoder.Run()) return null;
        var builder = new StringBuilder(Header);
        if (baseName is not null) builder.Append(BaseMarker).Append(baseName);
        builder.Append('\n');
        foreach (var op in encoder.Ops) builder.Append(op).Append('\n');
        var delta = builder.ToString();
        var rebuilt = Decode(delta, baseText);
        if (!string.Equals(rebuilt, target, StringComparison.Ordinal)) throw new InvalidOperationException("GoldenDelta.Encode wrote a delta that does not rebuild its golden: a bug in the encoder.");
        return delta;
    }

    private sealed class Encoder
    {
        private readonly string[] target;
        private readonly string[]? baseLines;
        private readonly int[] targetIds;
        private readonly int[]? baseIds;
        private readonly int[] close;
        private readonly string?[] paths;
        private readonly Dictionary<string, List<(int Start, int End)>> blocksByOpening = new(StringComparer.Ordinal);
        public readonly List<string> Ops = [];

        public Encoder(string[] target, string[]? baseLines)
        {
            this.target = target;
            this.baseLines = baseLines;
            var ids = new Dictionary<string, int>(StringComparer.Ordinal);
            targetIds = Intern(target, ids);
            baseIds = baseLines is null ? null : Intern(baseLines, ids);
            close = Blocks(target);
            paths = JsonPaths.Of(target);
            for (var index = 0; index < target.Length; index++)
            {
                var end = close[index];
                if (end < 0 || end - index + 1 < MinBlockLines) continue;
                var opening = target[index].TrimEnd();
                if (!blocksByOpening.TryGetValue(opening, out var list)) blocksByOpening[opening] = list = [];
                list.Add((index, end));
            }
        }

        private static int[] Intern(string[] lines, Dictionary<string, int> ids)
        {
            var result = new int[lines.Length];
            for (var index = 0; index < lines.Length; index++)
            {
                if (!ids.TryGetValue(lines[index], out var id)) ids[lines[index]] = id = ids.Count;
                result[index] = id;
            }
            return result;
        }

        public bool Run()
        {
            if (baseLines is null)
            {
                SelfSpan(0, target.Length);
                return true;
            }
            var edits = LineDiff.Script(baseIds!, 0, baseIds!.Length, targetIds, 0, targetIds.Length, Math.Min(MaxBaseEdits, Math.Max(16, target.Length * 7 / 10)));
            if (edits is null) return false;
            var at = 0;
            while (at < edits.Count)
            {
                if (edits[at].Kind == '=')
                {
                    var count = 0;
                    var first = edits[at].Target;
                    while (at < edits.Count && edits[at].Kind == '=') { count++; at++; }
                    Copy(count, first + count);
                    continue;
                }
                var deleted = new List<int>();
                var inserted = new List<int>();
                for (; at < edits.Count && edits[at].Kind != '='; at++)
                    if (edits[at].Kind == '-') deleted.Add(edits[at].Source);
                    else inserted.Add(edits[at].Target);
                var replaced = Math.Min(deleted.Count, inserted.Count);
                for (var index = 0; index < replaced; index++) Ops.Add("~" + target[inserted[index]]);
                for (var index = replaced; index < deleted.Count; index++) Ops.Add("-" + baseLines[deleted[index]]);
                if (inserted.Count - replaced >= MinSelfSearchLines) SelfSpan(inserted[replaced], inserted[^1] + 1);
                else for (var index = replaced; index < inserted.Count; index++) Ops.Add("+" + target[inserted[index]]);
            }
            return true;
        }

        private void Copy(int count, int next) =>
            Ops.Add(next < target.Length - 1 && paths[next] is { Length: > 0 } path ? $"={count}  {path}" : $"={count}");

        // Lines start..end of the target: a block (an object or array of at least four lines) like an earlier block with
        // the same opening line is written as that block's changes, anything else as it is.
        private void SelfSpan(int start, int end)
        {
            var position = start;
            while (position < end)
            {
                var last = close[position];
                if (last >= 0 && last < end && last - position + 1 >= MinBlockLines && BestEarlierBlock(position, last) is { } best)
                {
                    var swap = best.Swap is { } pair ? $" {JsonSerializer.Serialize(pair.From, SwapText)}→{JsonSerializer.Serialize(pair.To, SwapText)}" : "";
                    var path = paths[position] is { Length: > 0 } named ? "  " + named : "";
                    Ops.Add($"@ {best.Start + 1}-{best.End + 1}{swap}{path}");
                    Ops.AddRange(best.Ops);
                    position = last + 1;
                    continue;
                }
                Ops.Add("+" + target[position]);
                position++;
            }
        }

        private sealed record Match(int Start, int End, (string From, string To)? Swap, List<string> Ops);

        private Match? BestEarlierBlock(int start, int end)
        {
            if (!blocksByOpening.TryGetValue(target[start].TrimEnd(), out var candidates)) return null;
            var length = end - start + 1;
            var budget = length * 7 / 10;
            Match? best = null;
            var upper = candidates.Count - 1;
            while (upper >= 0 && candidates[upper].End >= start) upper--;
            for (int index = upper, seen = 0; index >= 0 && seen < Candidates; index--)
            {
                var (sourceStart, sourceEnd) = candidates[index];
                if (sourceEnd >= start) continue;
                seen++;
                if (Math.Abs(sourceEnd - sourceStart + 1 - length) >= budget) continue;
                var plain = target[sourceStart..(sourceEnd + 1)];
                foreach (var (lines, swap) in Variants(plain, start))
                {
                    var ops = BlockOps(lines, start, end, budget - 1);
                    if (ops is null || ops.Count + 1 >= budget) continue;
                    budget = ops.Count + 1;
                    best = new Match(sourceStart, sourceEnd, swap, ops);
                }
            }
            return best;
        }

        // The earlier block as it is, and with the first text that differs from the target swapped all through it.
        private IEnumerable<(string[] Lines, (string From, string To)? Swap)> Variants(string[] source, int targetStart)
        {
            yield return (source, null);
            var line = 0;
            while (line < source.Length && targetStart + line < target.Length && string.Equals(source[line], target[targetStart + line], StringComparison.Ordinal)) line++;
            if (line >= source.Length || targetStart + line >= target.Length) yield break;
            if (Swap(source[line], target[targetStart + line]) is not { } swap) yield break;
            yield return ([.. source.Select(text => text.Replace(swap.From, swap.To, StringComparison.Ordinal))], swap);
        }

        private List<string>? BlockOps(string[] source, int start, int end, int budget)
        {
            var ids = new Dictionary<string, int>(StringComparer.Ordinal);
            var sourceIds = Intern(source, ids);
            var blockIds = Intern(target[start..(end + 1)], ids);
            var edits = LineDiff.Script(sourceIds, 0, sourceIds.Length, blockIds, 0, blockIds.Length, budget * 2);
            if (edits is null) return null;
            var ops = new List<string>();
            var at = 0;
            while (at < edits.Count)
            {
                if (edits[at].Kind == '=')
                {
                    var count = 0;
                    while (at < edits.Count && edits[at].Kind == '=') { count++; at++; }
                    ops.Add("=" + count.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    var deleted = new List<int>();
                    var inserted = new List<int>();
                    for (; at < edits.Count && edits[at].Kind != '='; at++)
                        if (edits[at].Kind == '-') deleted.Add(edits[at].Source);
                        else inserted.Add(edits[at].Target);
                    var replaced = Math.Min(deleted.Count, inserted.Count);
                    for (var index = 0; index < replaced; index++) ops.Add("~" + target[start + inserted[index]]);
                    for (var index = replaced; index < deleted.Count; index++) ops.Add("-" + source[deleted[index]]);
                    for (var index = replaced; index < inserted.Count; index++) ops.Add("+" + target[start + inserted[index]]);
                }
                if (ops.Count >= budget) return null;
            }
            return ops;
        }

        // The differing middle of two lines, widened to whole words: "source-job-a11" and "source-job-a12" give a11 → a12.
        private static (string From, string To)? Swap(string source, string target)
        {
            var head = 0;
            while (head < source.Length && head < target.Length && source[head] == target[head]) head++;
            int sourceTail = source.Length, targetTail = target.Length;
            while (sourceTail > head && targetTail > head && source[sourceTail - 1] == target[targetTail - 1]) { sourceTail--; targetTail--; }
            while (head > 0 && IsWord(source[head - 1])) head--;
            while (sourceTail < source.Length && IsWord(source[sourceTail])) { sourceTail++; targetTail++; }
            var from = source[head..sourceTail];
            var to = target[head..targetTail];
            if (from.Length == 0 || from.Trim().Length != from.Length || to.Trim().Length != to.Length) return null;
            return (from, to);
        }

        private static bool IsWord(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

        // For every line that opens an object or an array (it ends with '{' or '['), the line that closes it; else -1.
        private static int[] Blocks(string[] lines)
        {
            var close = new int[lines.Length];
            Array.Fill(close, -1);
            var open = new Stack<int>();
            for (var index = 0; index < lines.Length; index++)
            {
                var trimmed = lines[index].Trim();
                if (trimmed.Length == 0) continue;
                if (trimmed[0] is '}' or ']' && open.Count > 0) close[open.Pop()] = index;
                if (trimmed[^1] is '{' or '[') open.Push(index);
            }
            return close;
        }
    }

    // A human-readable account of a re-recorded golden: the changed lines of its full text, each hunk with its JSON path.
    public static string Describe(string before, string after, int maxLines = 60)
    {
        var oldLines = before.Split('\n');
        var newLines = after.Split('\n');
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        var edits = LineDiff.Script(Intern(oldLines, ids), 0, oldLines.Length, Intern(newLines, ids), 0, newLines.Length, 3000);
        if (edits is null) return "more than 3,000 lines changed: read the golden's own diff";
        var paths = JsonPaths.Of(newLines);
        var builder = new StringBuilder();
        var written = 0;
        var removed = 0;
        var added = 0;
        var inHunk = false;
        var targetAt = 0;
        foreach (var (kind, sourceIndex, targetIndex) in edits)
        {
            if (kind != '-') targetAt = targetIndex + 1;
            if (kind == '=') { inHunk = false; continue; }
            if (kind == '-') removed++; else added++;
            if (written >= maxLines) continue;
            if (!inHunk)
            {
                var at = Math.Clamp(kind == '+' ? targetIndex : targetAt, 0, newLines.Length - 1);
                builder.Append(CultureInfo.InvariantCulture, $"@@ line {at + 1}  {paths[at]}\n");
                inHunk = true;
                written++;
            }
            builder.Append(kind).Append(kind == '-' ? oldLines[sourceIndex] : newLines[targetIndex]).Append('\n');
            written++;
        }
        if (written >= maxLines) builder.Append("... (cut)\n");
        return builder.Insert(0, $"{removed} line(s) removed, {added} added\n").ToString();

        static int[] Intern(string[] lines, Dictionary<string, int> ids)
        {
            var result = new int[lines.Length];
            for (var index = 0; index < lines.Length; index++)
            {
                if (!ids.TryGetValue(lines[index], out var id)) ids[lines[index]] = id = ids.Count;
                result[index] = id;
            }
            return result;
        }
    }
}

// Myers' line diff (O((N+M)D) time, O(D²) memory) over interned lines: the edit script that turns a into b, or null when it
// needs more than maxEdits insertions and deletions.
internal static class LineDiff
{
    // Kind '=' (Source and Target both set), '-' (Source), '+' (Target); indexes relative to the given starts.
    public static List<(char Kind, int Source, int Target)>? Script(int[] a, int aStart, int aLength, int[] b, int bStart, int bLength, int maxEdits)
    {
        var max = Math.Min(aLength + bLength, Math.Max(0, maxEdits));
        var offset = max + 1;
        var v = new int[2 * max + 3];
        var trace = new List<int[]>();
        var found = -1;
        for (var d = 0; d <= max && found < 0; d++)
        {
            for (var k = -d; k <= d; k += 2)
            {
                var x = k == -d || (k != d && v[offset + k - 1] < v[offset + k + 1]) ? v[offset + k + 1] : v[offset + k - 1] + 1;
                var y = x - k;
                while (x < aLength && y < bLength && a[aStart + x] == b[bStart + y]) { x++; y++; }
                v[offset + k] = x;
                if (x >= aLength && y >= bLength) { found = d; break; }
            }
            var snapshot = new int[2 * d + 1];
            Array.Copy(v, offset - d, snapshot, 0, snapshot.Length);
            trace.Add(snapshot);
        }
        if (found < 0) return null;
        var edits = new List<(char, int, int)>();
        int px = aLength, py = bLength;
        for (var d = found; d > 0; d--)
        {
            var previous = trace[d - 1];
            var k = px - py;
            var down = k == -d || (k != d && previous[k - 1 + d - 1] < previous[k + 1 + d - 1]);
            var priorK = down ? k + 1 : k - 1;
            var priorX = previous[priorK + d - 1];
            var priorY = priorX - priorK;
            var (startX, startY) = down ? (priorX, priorY + 1) : (priorX + 1, priorY);
            while (px > startX && py > startY) { edits.Add(('=', px - 1, py - 1)); px--; py--; }
            if (down) edits.Add(('+', -1, py - 1)); else edits.Add(('-', px - 1, -1));
            px = priorX;
            py = priorY;
        }
        while (px > 0 && py > 0) { edits.Add(('=', px - 1, py - 1)); px--; py--; }
        edits.Reverse();
        return edits;
    }
}

// The JSON path of every line of an indented JSON text ("Tables[Invoice].Rows[2].Status"), for the comments of a delta and
// the account of a re-record. An array element that opens with a "Table", "Run", "Step", "Scenario", "Case" or "Name"
// text is named by it instead of its index.
internal static partial class JsonPaths
{
    private sealed class Frame(string path, bool array)
    {
        public string Path { get; } = path;
        public bool Array { get; } = array;
        public int Count { get; set; }
    }

    public static string?[] Of(string[] lines)
    {
        var paths = new string?[lines.Length];
        var frames = new Stack<Frame>();
        for (var index = 0; index < lines.Length; index++)
        {
            var trimmed = lines[index].Trim();
            if (trimmed.Length == 0) continue;
            if (trimmed[0] is '}' or ']')
            {
                if (frames.Count > 0) paths[index] = frames.Pop().Path;
                continue;
            }
            var parent = frames.Count > 0 ? frames.Peek() : null;
            string path;
            var key = Key().Match(trimmed);
            if (parent is null) path = "";
            else if (parent.Array)
            {
                var name = trimmed == "{" && index + 1 < lines.Length && Name().Match(lines[index + 1].Trim()) is { Success: true } named
                    ? named.Groups["value"].Value
                    : parent.Count.ToString(CultureInfo.InvariantCulture);
                parent.Count++;
                path = $"{parent.Path}[{name}]";
            }
            else path = key.Success ? (parent.Path.Length == 0 ? key.Groups["key"].Value : $"{parent.Path}.{key.Groups["key"].Value}") : parent.Path;
            paths[index] = path;
            if (trimmed[^1] is '{' or '[') frames.Push(new Frame(path, trimmed[^1] == '['));
        }
        return paths;
    }

    [GeneratedRegex("^\"(?<key>(?:[^\"\\\\]|\\\\.)*)\": ")]
    private static partial Regex Key();

    [GeneratedRegex("^\"(?:Table|Run|Step|Scenario|Case|Name)\": \"(?<value>[^\"\\\\]{1,60})\",?$")]
    private static partial Regex Name();
}
