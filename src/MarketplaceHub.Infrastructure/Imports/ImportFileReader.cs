using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Imports;

public sealed record ParsedImportRow(int RowNumber, IReadOnlyDictionary<string, string> Values, IReadOnlyList<string> Errors);
public sealed record XlsxTableRow(int RowNumber, IReadOnlyList<string> Cells, IReadOnlyList<int> FormulaColumns);
public sealed record XlsxTable(IReadOnlyList<string> Headers, IReadOnlyList<XlsxTableRow> Rows);

public static class ImportFileReader
{
    // A CSV number written "1.250" (Turkish Excel's "#.##0") reads as a decimal point elsewhere: price 1,25 TL, stock 1.
    // A lone dot with exactly three digits after it is refused, as in the product file transfer, instead of guessed.
    // An XLSX number cell holds the number itself; an XLSX text cell is checked like the CSV text.
    private static readonly HashSet<string> NumberFields = new(StringComparer.OrdinalIgnoreCase) { "listPrice", "salePrice", "stock", "desi", "vatRate", "warrantyMonths", "deliveryDays" };

    // Excel in Turkish locales saves CSV as Windows-1254 with ';' between fields. The reader accepts UTF-8
    // (with or without BOM) and UTF-16 with a BOM, and falls back to Windows-1254 when the bytes are not valid UTF-8; the
    // delimiter is the one of ',', ';' or tab that the header uses most. Quoted fields may span lines.
    public static IEnumerable<ParsedImportRow> ReadCsv(Stream stream, IReadOnlyDictionary<string, string> mappings)
    {
        var text = DecodeCsv(stream);
        var records = ParseCsvRecords(text, SniffDelimiter(text)).GetEnumerator();
        if (!records.MoveNext()) throw new InvalidDataException("CSV başlık satırı yok.");
        var headers = records.Current.Cells.Select(header => header.Trim()).ToList();
        if (headers.Count == 0 || headers.Any(string.IsNullOrWhiteSpace)) throw new InvalidDataException("CSV başlıkları geçersiz.");
        while (records.MoveNext())
        {
            var (rowNumber, cells) = records.Current;
            if (cells.All(string.IsNullOrWhiteSpace)) continue;
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); var errors = new List<string>();
            for (var index = 0; index < headers.Count; index++)
            {
                var source = headers[index]; if (!mappings.TryGetValue(source, out var target)) continue; var value = index < cells.Count ? cells[index].Trim() : string.Empty;
                if (LooksLikeFormula(value)) errors.Add($"{source}: formül benzeri içerik reddedildi."); else values[target] = value;
                if (NumberFields.Contains(target) && ProductTransferFileParser.IsAmbiguousThousands(string.Concat(value.Where(character => !char.IsWhiteSpace(character)))))
                    errors.Add($"{source}: \"{value}\" belirsiz: {ProductTransferFileParser.AmbiguousThousandsAdvice}");
            }
            ValidateRequired(values, errors); ValidateCardTerms(values, errors, fromCsv: true); yield return new ParsedImportRow(rowNumber, values, errors);
        }
    }

    public static IEnumerable<ParsedImportRow> ReadXlsx(Stream stream, IReadOnlyDictionary<string, string> mappings, long maximumBytes)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true); ValidateArchive(archive, maximumBytes);
        var sharedStrings = ReadSharedStrings(archive);
        var sheet = archive.Entries.Where(entry => entry.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase)
            && entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(entry => entry.FullName, StringComparer.Ordinal).FirstOrDefault()
        ?? throw new InvalidDataException("XLSX worksheet bulunamadı.");
        using var source = sheet.Open(); using var reader = XmlReader.Create(source, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true });
        List<string>? headers = null; var rowNumber = 0; var budget = new XlsxBudget();
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "row") continue; rowNumber = RowNumber(reader, rowNumber, budget); var cells = ReadXlsxRow(reader.ReadSubtree(), sharedStrings, budget);
            if (headers is null)
            {
                // Excel writes formatted but empty cells after the last title (a coloured header band): they are no
                // column, so they are dropped instead of making the whole file "invalid headers". A gap between titles
                // still is.
                headers = Dense(cells, budget);
                while (headers.Count > 0 && string.IsNullOrWhiteSpace(headers[^1])) headers.RemoveAt(headers.Count - 1);
                if (headers.Count == 0 || headers.Any(string.IsNullOrWhiteSpace)) throw new InvalidDataException("XLSX başlıkları geçersiz.");
                continue;
            }
            // An empty row (cleared contents, formatting left) is skipped, as in the CSV, instead of "title/sku: zorunlu".
            if (cells.Values.All(cell => !cell.IsFormula && string.IsNullOrWhiteSpace(cell.Value))) continue;
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); var errors = new List<string>();
            foreach (var (index, cell) in cells)
            {
                if (cell.IsFormula) { errors.Add($"{headers.ElementAtOrDefault(index) ?? index.ToString(CultureInfo.InvariantCulture)}: formül reddedildi."); continue; }
                if (index < headers.Count && mappings.TryGetValue(headers[index], out var target))
                {
                    values[target] = cell.Value.Trim();
                    // A number typed as text ("1.250" in a text-formatted cell) is the CSV's ambiguity; a number cell holds
                    // the number itself and is never checked.
                    if (cell.IsText && NumberFields.Contains(target) && ProductTransferFileParser.IsAmbiguousThousands(string.Concat(cell.Value.Where(character => !char.IsWhiteSpace(character)))))
                        errors.Add($"{headers[index]}: \"{cell.Value.Trim()}\" belirsiz: {ProductTransferFileParser.AmbiguousThousandsAdvice}");
                }
            }
            ValidateRequired(values, errors); ValidateCardTerms(values, errors, fromCsv: false); yield return new ParsedImportRow(rowNumber, values, errors);
        }
    }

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
            rows.Add(new XlsxTableRow(rowNumber, Dense(cells, budget), cells.Where(cell => cell.Value.IsFormula).Select(cell => cell.Key).ToArray()));
        }
        return new XlsxTable(headers ?? [], rows);
    }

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
    // memory. The files read here (product transfer up to 20,000 rows, commission tariffs, promotion offers, the catalog
    // import) stay far below the caps.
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
        if (++budget.Rows > MaximumRows) throw new InvalidDataException($"XLSX en fazla {MaximumRows:N0} satır içerebilir; dosyayı bölerek yükleyin.");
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
                if (index >= MaximumColumns) throw new InvalidDataException($"XLSX en fazla {MaximumColumns:N0} sütun içerebilir.");
                if (++budget.Cells > MaximumCells) throw new InvalidDataException($"XLSX en fazla {MaximumCells:N0} hücre içerebilir; dosyayı bölerek yükleyin.");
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
        if (budget.Cells > MaximumCells) throw new InvalidDataException($"XLSX en fazla {MaximumCells:N0} hücre içerebilir; dosyayı bölerek yükleyin.");
        var result = new List<string>(width);
        for (var index = 0; index < width; index++) result.Add(cells.TryGetValue(index, out var cell) ? cell.Value.Trim() : string.Empty);
        return result;
    }
    // Garanti Süresi (Ay) and Teslimat Süresi (Gün), when the file gives them: whole numbers within the editor's limits
    // (0-240 months, 0 = no warranty; 1-30 days). An empty cell, or a file without the column, gives none.
    private static void ValidateCardTerms(IReadOnlyDictionary<string, string> values, ICollection<string> errors, bool fromCsv)
    {
        if (!TryWarrantyMonths(values, out _)) errors.Add($"warrantyMonths: {WarrantyMonthsInvalid}");
        if (!TryDeliveryDays(values, out _)) errors.Add($"deliveryDays: {ProductDeliveryDays.InvalidMessage}");
        // Stok: a whole number of units, 0 included, as the editor and the products Excel take it (a fraction or a minus
        // became 2.5 units or a silent 0). Desi: above 0 and at most 9,999 (one above it, or 0, left the card without a
        // desi and quietly made it a draft). Scan, 13 Nov 2026.
        // A "1.250" is refused as ambiguous already (one error per cell).
        if (!Ambiguous(values, "stock") && !TryWholeNumber(values, "stock", 0, MaximumStock, out _)) errors.Add($"stock: {StockInvalid}");
        if (!Ambiguous(values, "desi") && !TryDesi(values, out _)) errors.Add($"desi: {DesiInvalid}");
        // KDV: the product transfer's rule (ProductTransferFileParser.ParseVat), one of BulkProductFields.VatRates; a
        // cell that is not such a rate (18, 7.5, "-") is a row error instead of a card with a wrong or no VAT (A-10).
        if (!Ambiguous(values, "vatRate") && VatRate(values, fromCsv) is { Kind: ProductTransferValueKind.Invalid } vat) errors.Add($"vatRate: {vat.Error}");
    }

    // The row's KDV cell as the product transfer reads it; Empty when the cell is empty or the file has no KDV column.
    // A removal ("-", "SİL") is refused with the import's own wording: the transfer's "empty leaves it unchanged" does
    // not hold for a new card, whose VAT stays empty.
    internal static ProductTransferValue VatRate(IReadOnlyDictionary<string, string> values, bool fromCsv)
    {
        if (!values.TryGetValue("vatRate", out var text) || string.IsNullOrWhiteSpace(text)) return ProductTransferValue.Empty;
        var trimmed = text.Trim();
        if (trimmed is "-" or "–" or "—" || CatalogKeyNormalizer.Key(trimmed) == "SIL") return ProductTransferValue.Invalid(VatRemovalInvalid);
        return ProductTransferFileParser.ParseVat(text, fromCsv);
    }

    public const string VatRemovalInvalid = "KDV oranı silinemez. Hücre boşsa mevcut üründe KDV değişmez, yeni üründe boş kalır.";

    private static bool Ambiguous(IReadOnlyDictionary<string, string> values, string field) =>
        values.TryGetValue(field, out var text) && ProductTransferFileParser.IsAmbiguousThousands(string.Concat(text.Where(character => !char.IsWhiteSpace(character))));

    public const string WarrantyMonthsInvalid = "Garanti süresi 0-240 ay arasında tam sayı olmalıdır.";
    public const int MaximumStock = 1_000_000_000;
    public const string StockInvalid = "Stok 0 ile 1.000.000.000 arasında tam sayı olmalıdır.";
    public static readonly string DesiInvalid = $"Desi sıfırdan büyük ve en fazla {ProductDesi.MaximumText} olmalıdır.";

    // True with null for an empty cell; false for a desi that is not a number above 0 and at most ProductDesi.Maximum.
    internal static bool TryDesi(IReadOnlyDictionary<string, string> values, out decimal? desi)
    {
        desi = null;
        if (!values.TryGetValue("desi", out var text) || string.IsNullOrWhiteSpace(text)) return true;
        if (ImportJobProcessor.ParseDecimal(text) is not decimal parsed || parsed <= 0m || parsed > ProductDesi.Maximum) return false;
        desi = parsed;
        return true;
    }

    internal static bool TryWarrantyMonths(IReadOnlyDictionary<string, string> values, out int? months) => TryWholeNumber(values, "warrantyMonths", 0, BulkProductFields.MaxWarrantyMonths, out months);

    internal static bool TryDeliveryDays(IReadOnlyDictionary<string, string> values, out int? days) => TryWholeNumber(values, "deliveryDays", ProductDeliveryDays.Min, ProductDeliveryDays.Max, out days);

    // True with null for an empty cell; false for a value that is not a whole number within min..max.
    private static bool TryWholeNumber(IReadOnlyDictionary<string, string> values, string field, int min, int max, out int? number)
    {
        number = null;
        if (!values.TryGetValue(field, out var text) || string.IsNullOrWhiteSpace(text)) return true;
        if (ImportJobProcessor.ParseDecimal(text) is not decimal parsed || parsed != decimal.Truncate(parsed) || parsed < min || parsed > max) return false;
        number = (int)parsed;
        return true;
    }

    private static void ValidateRequired(IReadOnlyDictionary<string, string> values,
        ICollection<string> errors)
    {
        if (!values.TryGetValue("title", out var title)
            || string.IsNullOrWhiteSpace(title)) errors.Add("title: zorunlu");
        if (!values.TryGetValue("sku", out var sku) || string.IsNullOrWhiteSpace(sku)) errors.Add("sku: zorunlu");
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
