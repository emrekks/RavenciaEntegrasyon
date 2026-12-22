using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MarketplaceHub.Infrastructure.Adapters;

namespace MarketplaceHub.Infrastructure.Imports;

public sealed record ShopifyOrderCsvAddress(
    string? Name,
    string? Street,
    string? Address1,
    string? Address2,
    string? Company,
    string? City,
    string? Zip,
    string? Province,
    string? Country,
    string? Phone);

public sealed record ShopifyOrderCsvLine(string? Sku, string Title, decimal? UnitPrice);

public sealed record ShopifyOrderCsvOrder(
    string OrderNumber,
    DateTimeOffset? CreatedAt,
    string? Currency,
    decimal? Total,
    decimal? DiscountAmount,
    string? Email,
    string? Phone,
    string? FinancialStatus,
    string? FulfillmentStatus,
    string? PaymentMethod,
    ShopifyOrderCsvAddress BillingAddress,
    ShopifyOrderCsvAddress ShippingAddress,
    IReadOnlyList<ShopifyOrderCsvLine> Lines,
    IReadOnlyList<ShopifyOrderCsvCellIssue>? Issues = null)
{
    private const int MaximumReportedCells = 3;

    // Why the order cannot be imported, or null: only the cells that would be written for it count. money: its amounts, unit
    // prices and currency; identity: its lines' SKU and name.
    public string? Refusal(bool money, bool identity)
    {
        var bad = (Issues ?? []).Where(issue => issue.Money ? money : identity).Select(issue => issue.Text).ToArray();
        return bad.Length == 0 ? null
            : string.Join(" ", bad.Take(MaximumReportedCells)) + (bad.Length > MaximumReportedCells ? $" Aynı siparişte {bad.Length - MaximumReportedCells} hücre daha hatalı." : "");
    }
}

// Money: an amount, a unit price or the currency; otherwise a line's SKU or name.
public sealed record ShopifyOrderCsvCellIssue(bool Money, string Text);

public sealed record ShopifyOrderCsvParseResult(int FileRows, int SkippedRows, IReadOnlyList<ShopifyOrderCsvOrder> Orders);

public static partial class ShopifyOrderCsvParser
{
    private const int MaximumRows = 50_000;
    private const int MaximumOrders = 10_000;
    private const int MaximumCellCharacters = 65_536;
    private const int MaximumSkuCharacters = 160;
    private const int MaximumTitleCharacters = 512;
    private static readonly string[] RequiredHeaders = ["Name", "Lineitem name"];

    // Columns that decide which order or line a row belongs to, or carry money or a quantity: named twice, the file does not
    // say which one counts, so it is refused. Any other column may repeat (Shopify's documented export lists "Phone" twice);
    // its first filled cell is read.
    private static readonly HashSet<string> SingleHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Name", "Id", "Lineitem name", "Lineitem sku", "Lineitem quantity", "Currency", "Subtotal", "Shipping", "Taxes", "Total",
        "Discount Amount", "Lineitem price", "Lineitem compare at price", "Lineitem discount", "Refunded Amount",
        "Outstanding Balance", "Checkout fees"
    };

    // "Tax 1 Value" to "Tax 5 Value" are amounts too.
    private static bool IsSingleHeader(string name) => SingleHeaders.Contains(name)
        || name.StartsWith("Tax ", StringComparison.OrdinalIgnoreCase) && name.EndsWith(" Value", StringComparison.OrdinalIgnoreCase);

    // ISO 4217 currencies whose smallest unit is not a hundredth; every other one (or an order without a currency) has two decimals.
    private static readonly HashSet<string> ThreeDecimalCurrencies = new(StringComparer.Ordinal) { "BHD", "IQD", "JOD", "KWD", "LYD", "OMR", "TND" };
    private static readonly HashSet<string> WholeCurrencies = new(StringComparer.Ordinal)
    {
        "BIF", "CLP", "DJF", "GNF", "ISK", "JPY", "KMF", "KRW", "PYG", "RWF", "UGX", "VND", "VUV", "XAF", "XOF", "XPF"
    };

    // Digits, then optionally a point and decimals: no sign, grouping, exponent or currency symbol. Twelve whole digits fit the
    // amount columns (numeric(19,4)) with room for net + discount.
    [GeneratedRegex(@"^[0-9]{1,12}(?:\.(?<decimals>[0-9]{1,3}))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex PlainAmount();

    public static ShopifyOrderCsvParseResult Parse(TextReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var records = ReadRecords(reader);
        if (records.Count < 2) throw new FormatException("Shopify CSV dosyasında başlık ve en az bir sipariş satırı bulunmalı.");

        var headerColumns = records[0].Select((value, index) => (Name: value.Trim().TrimStart('\uFEFF'), Index: index))
            .Where(x => !string.IsNullOrWhiteSpace(x.Name)).ToArray();
        var duplicateHeader = headerColumns.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1 && IsSingleHeader(group.Key));
        if (duplicateHeader is not null) throw new FormatException($"CSV dosyasında '{duplicateHeader.Key}' başlığı birden fazla kez kullanılmış.");
        var headers = headerColumns.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(x => x.Index).ToArray(), StringComparer.OrdinalIgnoreCase);
        foreach (var required in RequiredHeaders)
            if (!headers.ContainsKey(required)) throw new FormatException($"Shopify CSV dosyasında '{required}' sütunu bulunamadı.");

        if (records.Count - 1 > MaximumRows) throw new FormatException("Shopify CSV dosyası tek seferde en fazla 50.000 satır içerebilir.");

        var grouped = new Dictionary<string, OrderAccumulator>(StringComparer.OrdinalIgnoreCase);
        var skippedRows = 0;
        for (var rowIndex = 1; rowIndex < records.Count; rowIndex++)
        {
            var record = records[rowIndex];
            if (record.All(string.IsNullOrWhiteSpace)) continue;
            // A row longer than the header is read under the wrong columns: "12,50" without quotes is Total 12 and Discount
            // 50, and the empty cells it pushes past the header are the only sign of it. So no extra cell is tolerated,
            // empty or not; a file whose rows all end in a comma has that comma in its header too.
            if (record.Length > records[0].Length)
                throw new FormatException($"CSV {rowIndex + 1}. satırında {record.Length} hücre var, başlıkta {records[0].Length}. Virgül içeren değer tırnak içinde olmalı; tutarda ondalık ayırıcı nokta olmalı (1250.50). "
                    + "Değerler doğru sütundaysa ve fazla hücreler boşsa, son başlığın sağındaki boş sütunları silip dosyayı yeniden kaydedin.");

            string Get(string name)
            {
                if (!headers.TryGetValue(name, out var indexes)) return "";
                return indexes.Where(index => index < record.Length).Select(index => record[index].Trim()).FirstOrDefault(value => value.Length > 0) ?? "";
            }

            var orderNumber = Get("Name");
            if (string.IsNullOrWhiteSpace(orderNumber)) { skippedRows++; continue; }
            var normalized = NormalizeOrderNumber(orderNumber);
            if (normalized.Length == 0) { skippedRows++; continue; }
            if (!grouped.TryGetValue(normalized, out var order))
            {
                order = new OrderAccumulator(orderNumber.Trim());
                grouped.Add(normalized, order);
            }

            order.Row = rowIndex + 1;
            // Read before the amounts: how many decimals an amount may have depends on it.
            order.SetCurrency(Get("Currency"));
            order.SetText("Email", Get("Email"));
            order.SetText("Phone", Get("Phone"));
            order.SetText("Financial Status", Get("Financial Status"));
            order.SetText("Fulfillment Status", Get("Fulfillment Status"));
            order.SetText("Payment Method", Get("Payment Method"));
            order.SetCreatedAt(Get("Created at"));
            order.SetAmount("Total", Get("Total"));
            order.SetAmount("Discount Amount", Get("Discount Amount"));
            order.SetAddress("Billing", Address(Get, "Billing"));
            order.SetAddress("Shipping", Address(Get, "Shipping"));

            var title = Get("Lineitem name");
            if (title.Length == 0) continue;
            var sku = NullIfEmpty(Get("Lineitem sku"));
            if (sku?.Length > MaximumSkuCharacters) order.AddIdentityIssue("Lineitem sku", $"en çok {MaximumSkuCharacters} karakter olabilir.");
            if (title.Length > MaximumTitleCharacters) order.AddIdentityIssue("Lineitem name", $"en çok {MaximumTitleCharacters} karakter olabilir.");
            var price = ParseOptionalAmount(Get("Lineitem price"), order, "Lineitem price");
            order.Lines.Add(new(sku, title, price));
        }

        if (grouped.Count > MaximumOrders) throw new FormatException("Shopify CSV dosyası tek seferde en fazla 10.000 sipariş içerebilir.");
        var orders = grouped.Values.Select(x => x.ToOrder()).ToArray();
        return new(records.Count - 1, skippedRows, orders);
    }

    public static string NormalizeOrderNumber(string? value)
    {
        var normalized = (value ?? "").Trim().TrimStart('#').Trim();
        return string.Concat(normalized.Where(character => !char.IsWhiteSpace(character)));
    }

    private static ShopifyOrderCsvAddress Address(Func<string, string> get, string prefix)
    {
        var fullName = NullIfEmpty(get($"{prefix} Name"));
        var address1 = NullIfEmpty(get($"{prefix} Address1"));
        var address2 = NullIfEmpty(get($"{prefix} Address2"));
        var street = NullIfEmpty(get($"{prefix} Street"));
        var company = NullIfEmpty(get($"{prefix} Company"));
        var city = NullIfEmpty(get($"{prefix} City"));
        var zip = NullIfEmpty(get($"{prefix} Zip"));
        var province = NullIfEmpty(get($"{prefix} Province Name")) ?? NullIfEmpty(get($"{prefix} Province"));
        var country = NullIfEmpty(get($"{prefix} Country"));
        var phone = NullIfEmpty(get($"{prefix} Phone"));
        return new(fullName, street, address1, address2, company, city, zip, province, country, phone);
    }

    // An amount as Shopify's own numbers are written: dot-decimal without grouping (RemoteJson's rule, "a comma is never read").
    // "12,50" would otherwise become 1250 and "1.234" could be a thousand or one and a bit, so anything that is not a plain
    // amount of the order's currency is refused with its row and column instead of being read as a number it may not be.
    private static decimal? ParseOptionalAmount(string value, OrderAccumulator order, string field)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var match = PlainAmount().Match(value);
        if (match.Success && FitsCurrency(match.Groups["decimals"].Value, order.Currency) && RemoteJson.TryParseDecimal(value, out var amount)) return amount;
        var shown = value.Length > 30 ? $"{value[..30]}…" : value;
        order.AddMoneyIssue(field, value.StartsWith('-')
            ? $"'{shown}' eksi tutar; tutar sıfır ya da artı olmalı."
            : $"'{shown}' tutar olarak okunamadı. Beklenen biçim 1250.50: ondalık ayırıcı nokta, binlik ayırıcı ve para simgesi yok.");
        return null;
    }

    // No more decimals than the currency has. Two are always allowed, but those the currency lacks must be zero ("1000.00" JPY).
    private static bool FitsCurrency(string decimals, string? currency)
    {
        var places = currency is null ? 2 : ThreeDecimalCurrencies.Contains(currency) ? 3 : WholeCurrencies.Contains(currency) ? 0 : 2;
        return decimals.Length <= Math.Max(2, places) && decimals.Skip(places).All(digit => digit == '0');
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static List<string[]> ReadRecords(TextReader reader)
    {
        var records = new List<string[]>();
        var record = new List<string>();
        var cell = new StringBuilder();
        var inQuotes = false;
        var atCellStart = true;
        while (true)
        {
            var code = reader.Read();
            if (code < 0) break;
            var character = (char)code;
            if (inQuotes)
            {
                if (character == '"')
                {
                    if (reader.Peek() == '"') { reader.Read(); Append('"'); }
                    else inQuotes = false;
                }
                else Append(character);
                continue;
            }

            if (character == '"' && atCellStart) { inQuotes = true; atCellStart = false; continue; }
            if (character == ',') { EndCell(); continue; }
            if (character is '\r' or '\n')
            {
                if (character == '\r' && reader.Peek() == '\n') reader.Read();
                EndRecord();
                continue;
            }
            Append(character);
        }
        if (inQuotes) throw new FormatException("CSV dosyasında kapanmamış tırnaklı alan var.");
        if (record.Count > 0 || cell.Length > 0) EndRecord();
        return records;

        void Append(char value)
        {
            if (cell.Length >= MaximumCellCharacters) throw new FormatException("CSV alanı izin verilen uzunluğu aşıyor.");
            cell.Append(value);
            atCellStart = false;
        }

        void EndCell()
        {
            record.Add(cell.ToString());
            cell.Clear();
            atCellStart = true;
        }

        void EndRecord()
        {
            EndCell();
            records.Add(record.ToArray());
            if (records.Count > MaximumRows + 1) throw new FormatException("Shopify CSV dosyası tek seferde en fazla 50.000 satır içerebilir.");
            record.Clear();
        }
    }

    private sealed class OrderAccumulator(string orderNumber)
    {
        private readonly Dictionary<string, string> text = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, decimal?> amounts = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ShopifyOrderCsvAddress> addresses = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<ShopifyOrderCsvCellIssue> issues = [];
        // The file's row being read, as a spreadsheet numbers it (the header is row 1).
        public int Row { get; set; }
        public string? Currency { get; private set; }
        public DateTimeOffset? CreatedAt { get; private set; }
        public List<ShopifyOrderCsvLine> Lines { get; } = [];

        public void SetText(string field, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            text.TryAdd(field, value);
        }

        public void SetCurrency(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var code = value.ToUpperInvariant();
            if (code.Length != 3 || !code.All(char.IsAsciiLetterUpper))
                AddMoneyIssue("Currency", $"'{(value.Length > 30 ? $"{value[..30]}…" : value)}' para birimi kodu değil; üç harfli kod beklenir (örnek TRY).");
            else if (Currency is not null && Currency != code) AddMoneyIssue("Currency", "para birimi siparişin önceki satırıyla tutarsız.");
            else Currency = code;
        }

        public void SetCreatedAt(string value)
        {
            if (CreatedAt is null && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var createdAt))
                CreatedAt = createdAt;
        }

        public void SetAmount(string field, string value)
        {
            var parsed = ParseOptionalAmount(value, this, field);
            if (parsed is null) return;
            if (amounts.TryGetValue(field, out var existing) && existing != parsed)
            {
                AddMoneyIssue(field, "tutar siparişin önceki satırıyla tutarsız.");
                return;
            }
            amounts.TryAdd(field, parsed);
        }

        public void SetAddress(string key, ShopifyOrderCsvAddress address)
        {
            if (!addresses.TryGetValue(key, out var existing)) { addresses.Add(key, address); return; }
            addresses[key] = new(
                existing.Name ?? address.Name, existing.Street ?? address.Street, existing.Address1 ?? address.Address1,
                existing.Address2 ?? address.Address2, existing.Company ?? address.Company, existing.City ?? address.City,
                existing.Zip ?? address.Zip, existing.Province ?? address.Province, existing.Country ?? address.Country,
                existing.Phone ?? address.Phone);
        }

        public void AddMoneyIssue(string field, string issue) => issues.Add(new(Money: true, Cell(field, issue)));
        public void AddIdentityIssue(string field, string issue) => issues.Add(new(Money: false, Cell(field, issue)));
        private string Cell(string field, string issue) => $"CSV {Row}. satır, '{field}' sütunu: {issue}";

        public ShopifyOrderCsvOrder ToOrder() => new(
            orderNumber,
            CreatedAt,
            Currency,
            amounts.GetValueOrDefault("Total"), amounts.GetValueOrDefault("Discount Amount"),
            text.GetValueOrDefault("Email"), text.GetValueOrDefault("Phone"), text.GetValueOrDefault("Financial Status"),
            text.GetValueOrDefault("Fulfillment Status"), text.GetValueOrDefault("Payment Method"),
            addresses.GetValueOrDefault("Billing") ?? new(null, null, null, null, null, null, null, null, null, null),
            addresses.GetValueOrDefault("Shipping") ?? new(null, null, null, null, null, null, null, null, null, null),
            Lines, issues);
    }
}
