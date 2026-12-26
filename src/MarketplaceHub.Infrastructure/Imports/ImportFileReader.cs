using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Imports;

// TextColumns: the columns whose cell is a text in the file (a number cell holds the number itself).
public sealed record XlsxTableRow(int RowNumber, IReadOnlyList<string> Cells, IReadOnlyList<int> FormulaColumns, IReadOnlySet<int> TextColumns)
{
    // A price typed as the text "1.250": one thousand two hundred fifty or a little over one, nobody can tell.
    public bool AmbiguousNumber(int column) => TextColumns.Contains(column) && column < Cells.Count
        && ProductTransferFileParser.IsAmbiguousThousands(string.Concat(Cells[column].Where(character => !char.IsWhiteSpace(character) && character is not ('₺' or '%'))));
}
public sealed record XlsxTable(IReadOnlyList<string> Headers, IReadOnlyList<XlsxTableRow> Rows);

public static class ImportFileReader
{
    // The first worksheet as a plain table: the header row's texts and, for every following non-empty row, its cell
    // texts by column (shared and inline strings, numbers as written). A formula cell is reported, never evaluated.
    // For files whose columns are matched by the caller (e.g. a marketplace's commission tariff export).
    public static XlsxTable ReadXlsxTable(Stream stream, long maximumBytes)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true); ValidateArchive(archive, maximumBytes);
        var sharedStrings = ReadSharedStrings(archive);
        var sheet = archive.Entries.Where(entry => entry.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase)
            && entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(entry => entry.FullName, StringComparer.Ordinal).FirstOrDefault()
        ?? throw new InvalidDataException("XLSX worksheet bulunamadı.");
        using var source = sheet.Open(); using var reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true });
        List<string>? headers = null; var rows = new List<XlsxTableRow>(); var rowNumber = 0; var budget = new XlsxBudget();
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "row") continue; rowNumber = RowNumber(reader, rowNumber, budget); var cells = ReadXlsxRow(reader.ReadSubtree(), sharedStrings, budget);
            if (headers is null) { headers = Dense(cells, budget); continue; }
            if (cells.Values.All(cell => string.IsNullOrWhiteSpace(cell.Value))) continue;
            rows.Add(new XlsxTableRow(rowNumber, Dense(cells, budget), cells.Where(cell => cell.Value.IsFormula).Select(cell => cell.Key).ToArray(),
                cells.Where(cell => cell.Value.IsText).Select(cell => cell.Key).ToHashSet()));
        }
        return new XlsxTable(headers ?? [], rows);
    }

    // Excel in Turkish locales saves CSV as Windows-1254 with ';' between fields. The reader accepts UTF-8
    // (with or without BOM) and UTF-16 with a BOM, and falls back to Windows-1254 when the bytes are not valid UTF-8; the
    // delimiter is the one of ',', ';' or tab that the header uses most. Quoted fields may span lines.
    internal static string DecodeCsv(Stream stream)
    {
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        // A byte order mark names the encoding (Excel's "Unicode text" is UTF-16 LE) and is never part
        // of the first header.
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        var offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        try { return new UTF8Encoding(false, true).GetString(bytes, offset, bytes.Length - offset); }
        catch (DecoderFallbackException) { return Windows1254.GetString(bytes, offset, bytes.Length - offset); }
    }

    private static readonly Encoding Windows1254 = CreateWindows1254();

    private static Encoding CreateWindows1254()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(1254);
    }

    internal static char SniffDelimiter(string text)
    {
        var counts = new Dictionary<char, int> { [','] = 0, [';'] = 0, ['\t'] = 0 };
        var quoted = false;
        var fieldStart = true;
        foreach (var character in text)
        {
            // As in ParseCsvRecords, only a quote that starts a field opens a quoted field.
            if (character == '"' && (quoted || fieldStart)) { quoted = !quoted; fieldStart = false; }
            else if (!quoted && character is '\r' or '\n') break;
            else if (!quoted && counts.ContainsKey(character)) { counts[character]++; fieldStart = true; }
            else if (!quoted && character != ' ') fieldStart = false;
        }
        var best = counts.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key == ',' ? 0 : pair.Key == ';' ? 1 : 2).First();
        return best.Value == 0 ? ',' : best.Key;
    }

    // One record per CSV row; a quoted field may contain the delimiter, doubled quotes and line breaks.
    // RowNumber is the line on which the record starts, so error reports point at the right line.
    // As in RFC 4180 a quote opens a quoted field only at the start of the field (leading spaces
    // allowed); inside an unquoted field (24" Monitör) it is a literal character.
    internal static IEnumerable<(int RowNumber, List<string> Cells)> ParseCsvRecords(string text, char delimiter)
    {
        var cells = new List<string>(); var current = new StringBuilder(); var quoted = false; var fieldQuoted = false; var line = 1; var recordStart = 1; var hasContent = false;
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (quoted)
            {
                if (character == '"')
                {
                    if (index + 1 < text.Length && text[index + 1] == '"') { current.Append('"'); index++; }
                    else quoted = false;
                }
                else
                {
                    if (character == '\n') line++;
                    current.Append(character);
                }
                continue;
            }
            if (character == '"' && !fieldQuoted && IsBlank(current)) { current.Clear(); quoted = true; fieldQuoted = true; hasContent = true; continue; }
            if (character == delimiter) { cells.Add(current.ToString()); current.Clear(); fieldQuoted = false; hasContent = true; continue; }
            if (character is '\r' or '\n')
            {
                if (character == '\r' && index + 1 < text.Length && text[index + 1] == '\n') index++;
                if (hasContent || current.Length > 0) { cells.Add(current.ToString()); yield return (recordStart, cells); }
                cells = []; current.Clear(); fieldQuoted = false; hasContent = false; line++; recordStart = line;
                continue;
            }
            current.Append(character); hasContent = true;
        }
        if (quoted) throw new InvalidDataException($"CSV tırnak yapısı geçersiz (satır {recordStart}).");
        if (hasContent || current.Length > 0) { cells.Add(current.ToString()); yield return (recordStart, cells); }
    }

    private static bool IsBlank(StringBuilder value)
    {
        for (var index = 0; index < value.Length; index++)
            if (value[index] is not (' ' or '\t')) return false;
        return true;
    }

    internal static void ValidateArchive(ZipArchive archive, long maximumBytes)
    {
        long expanded = 0;
        foreach (var entry in archive.Entries)
        {
            var path = entry.FullName.Replace('\\', '/'); if (path.Contains("../", StringComparison.Ordinal) || path.StartsWith("/", StringComparison.Ordinal)) throw new InvalidDataException("XLSX güvenli olmayan arşiv yolu içeriyor.");
            if (path.Contains("vbaProject", StringComparison.OrdinalIgnoreCase) || path.Contains("macrosheet", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Makrolu XLSX kabul edilmez.");
            if (path.StartsWith("xl/externalLinks/", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Dış bağlantılı XLSX kabul edilmez.");
            expanded = checked(expanded + entry.Length); if (entry.Length > maximumBytes || expanded > maximumBytes) throw new InvalidDataException("XLSX açılmış içerik boyutu üst sınırı aşıyor.");
        }
    }

    private static List<string> ReadSharedStrings(ZipArchive archive)
    {
        var entry = archive.GetEntry("xl/sharedStrings.xml"); if (entry is null) return [];
        var result = new List<string>(); using var source = entry.Open(); using var reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }); var current = new StringBuilder();
        // ReadElementContentAsString leaves the reader on the node after </t>, often </si> itself ("<si><t>A</t></si>",
        // as Excel and Trendyol write it): that node is looked at next, not skipped by another Read. An empty <si/> is
        // an empty string too.
        reader.Read();
        while (!reader.EOF)
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "si")
            {
                current.Clear();
                if (reader.IsEmptyElement) result.Add(string.Empty);
                reader.Read();
            }
            else if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "t") current.Append(reader.ReadElementContentAsString());
            else if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "si") { result.Add(current.ToString()); reader.Read(); }
            else reader.Read();
        }
        return result;
    }

    // Excel's own sheet limits, and the reader's caps on what a file may make it hold. A cell reference names its column
    // with one to three letters (A..XFD) and its row with digits; a row or cell past them, or a file with more rows,
    // columns or cells than the caps, is refused as invalid (the upload answers 422) instead of being expanded into
    // memory. The files read here (product transfer up to 20,000 rows, commission tariffs, promotion offers) stay
    // far below the caps.
    internal const int ExcelMaximumColumns = 16_384;
    internal const int ExcelMaximumRows = 1_048_576;
    internal const int MaximumRows = 200_000;
    internal const int MaximumColumns = 512;
    internal const long MaximumCells = 5_000_000;

    private sealed class XlsxBudget
    {
        public int Rows;
        public long Cells;
    }

    private static int RowNumber(XmlReader reader, int previous, XlsxBudget budget)
    {
        if (++budget.Rows > MaximumRows) throw new InvalidDataException($"XLSX en fazla {TurkishNumber.Count(MaximumRows)} satır içerebilir; dosyayı bölerek yükleyin.");
        var text = reader.GetAttribute("r");
        if (text is null) return previous + 1;
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number is < 1 or > ExcelMaximumRows)
            throw new InvalidDataException($"XLSX satır numarası geçersiz: \"{Shorten(text)}\".");
        return number;
    }

    private static Dictionary<int, XlsxCell> ReadXlsxRow(XmlReader reader, IReadOnlyList<string> sharedStrings, XlsxBudget budget)
    {
        var result = new Dictionary<int, XlsxCell>(); var previous = -1;
        using (reader)
        {
            while (reader.Read())
            {
                // A cell without a reference (it is optional) sits right after the one before it.
                if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "c") continue; var reference = reader.GetAttribute("r");
                var type = reader.GetAttribute("t"); var index = reference is null ? previous + 1 : ColumnIndex(reference);
                var value = string.Empty; var formula = false;
                if (index >= MaximumColumns) throw new InvalidDataException($"XLSX en fazla {TurkishNumber.Count(MaximumColumns)} sütun içerebilir.");
                if (++budget.Cells > MaximumCells) throw new InvalidDataException($"XLSX en fazla {TurkishNumber.Count((int)MaximumCells)} hücre içerebilir; dosyayı bölerek yükleyin.");
                previous = index;
                using var cellReader = reader.ReadSubtree();
                while (cellReader.Read())
                {
                    if (cellReader.NodeType == XmlNodeType.Element && cellReader.LocalName == "f")
                    {
                        formula = true;
                        cellReader.Skip();
                    }
                    else if (cellReader.NodeType == XmlNodeType.Element && cellReader.LocalName is "v"
                        or "t") value = cellReader.ReadElementContentAsString();
                }
                if (type == "s" && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var sharedIndex) && sharedIndex >= 0
                    && sharedIndex < sharedStrings.Count) value = sharedStrings[sharedIndex];
                result[index] = new XlsxCell(value, formula, type is "s" or "inlineStr" or "str");
            }
        }
        return result;
    }

    // The zero-based column of an A1 reference ("B7" -> 1). Anything but one to three ASCII letters followed by a row
    // number within Excel's sheet is refused, and so is a column past XFD.
    internal static int ColumnIndex(string reference)
    {
        var letters = 0;
        while (letters < reference.Length && char.IsAsciiLetter(reference[letters])) letters++;
        var digits = reference.AsSpan(letters);
        if (letters is < 1 or > 3 || digits.Length is < 1 or > 7 || digits.ContainsAnyExceptInRange('0', '9') || digits[0] == '0'
            || int.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture) > ExcelMaximumRows)
            throw new InvalidDataException($"XLSX hücre başvurusu geçersiz: \"{Shorten(reference)}\".");
        var index = 0;
        for (var position = 0; position < letters; position++) index = index * 26 + char.ToUpperInvariant(reference[position]) - 'A' + 1;
        if (index > ExcelMaximumColumns) throw new InvalidDataException($"XLSX hücre başvurusu Excel'in son sütununu (XFD) aşıyor: \"{Shorten(reference)}\".");
        return index - 1;
    }

    private static string Shorten(string text) => text.Length <= 16 ? text : text[..16] + "…";

    // A row as a list up to its last cell; the empty columns before that cell count toward the cell cap.
    private static List<string> Dense(Dictionary<int, XlsxCell> cells, XlsxBudget budget)
    {
        var width = cells.Keys.DefaultIfEmpty(-1).Max() + 1;
        budget.Cells += width - cells.Count;
        if (budget.Cells > MaximumCells) throw new InvalidDataException($"XLSX en fazla {TurkishNumber.Count((int)MaximumCells)} hücre içerebilir; dosyayı bölerek yükleyin.");
        var result = new List<string>(width);
        for (var index = 0; index < width; index++) result.Add(cells.TryGetValue(index, out var cell) ? cell.Value.Trim() : string.Empty);
        return result;
    }

    // A spreadsheet runs a cell that starts with '=', '@', or '+'/'-' followed by something that is not a
    // number. Plain signed numbers ("-5", "+90 532 000 00 00", "-12,5") and a lone "-" placeholder stay
    // importable.
    internal static bool LooksLikeFormula(string value)
    {
        var trimmed = value.TrimStart();
        if (trimmed.Length == 0) return false;
        if (trimmed[0] is '=' or '@') return true;
        if (trimmed[0] is not ('+' or '-')) return false;
        var rest = trimmed[1..].Trim();
        return rest.Length > 0 && !rest.All(character => char.IsAsciiDigit(character) || character is ' ' or '.' or ',' or '(' or ')');
    }

    private sealed record XlsxCell(string Value, bool IsFormula, bool IsText);
}
