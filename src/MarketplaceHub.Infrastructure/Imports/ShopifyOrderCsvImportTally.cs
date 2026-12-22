using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Adapters.Shopify;

namespace MarketplaceHub.Infrastructure.Imports;

// What one pass over the file did, order by order, and how the answer and the audit record tell it. Nothing is cut silently:
// a list longer than its limit ends with the names or the number of the rest, and the notes always stay.
internal sealed class ShopifyOrderCsvImportTally(ShopifyOrderCsvParseResult parsed)
{
    private const int MaximumRows = 25;
    private const int MaximumNames = 100;
    private const int MaximumAuditCharacters = 512;

    public List<ShopifyOrderCsvOrder> Unmatched { get; } = [];
    public List<(string Number, string Reason)> Refused { get; } = [];
    public List<string> Ambiguous { get; } = [];
    public List<string> MissingAmounts { get; } = [];
    public int Matched { get; set; }
    public int Updated { get; set; }
    public int UpdatedLines { get; set; }
    public int UnmatchedLines { get; set; }
    public int KeptInvoiced { get; set; }
    public int FilledInvoiced { get; set; }

    public bool EveryOrderRefused => Refused.Count == parsed.Orders.Count;

    // Every order of the file was refused: nothing is imported, and the answer names the cells, one order a line.
    public ServiceResult<ShopifyOrderCsvImportResult> Refusal() =>
        ServiceResult<ShopifyOrderCsvImportResult>.Fail("SHOPIFY_CSV_INVALID", string.Join("\n", RefusedRows().Prepend("Dosyadaki hiçbir sipariş aktarılmadı.")), 422);

    public ServiceResult<ShopifyOrderCsvImportResult> Result(DateTimeOffset now) => ServiceResult<ShopifyOrderCsvImportResult>.Ok(new(
        parsed.FileRows, parsed.Orders.Count, Matched, Updated, UpdatedLines, Unmatched.Count, Ambiguous.Count, UnmatchedLines,
        Unmatched.Take(MaximumRows).Select(order => order.OrderNumber).ToArray(),
        [.. RefusedRows(), .. Rows(Ambiguous, number => $"{number}: Birden fazla Shopify siparişiyle eşleşti; güvenlik için atlandı.", "atlandı"), .. Notes(now)],
        Refused.Count));

    public string AuditReason()
    {
        var reason = $"orders={parsed.Orders.Count};matched={Matched};updated={Updated};lines={UpdatedLines};unmatched={Unmatched.Count};ambiguous={Ambiguous.Count};refused={Refused.Count}";
        if (Refused.Count > 0) reason += $":{string.Join(',', Refused.Select(order => order.Number))}";
        return reason.Length <= MaximumAuditCharacters ? reason : $"{reason[..(MaximumAuditCharacters - 1)]}…";
    }

    private IEnumerable<string> RefusedRows() => Rows(Refused, order => $"{order.Number}: {order.Reason}", "reddedildi", order => order.Number);

    private static IEnumerable<string> Rows<T>(List<T> items, Func<T, string> row, string outcome, Func<T, string>? name = null)
    {
        foreach (var item in items.Take(MaximumRows)) yield return row(item);
        if (items.Count > MaximumRows)
            yield return $"{items.Count - MaximumRows} sipariş daha {outcome}: {Names(items.Skip(MaximumRows).Select(item => name?.Invoke(item) ?? $"{item}").ToList())}.";
    }

    private IEnumerable<string> Notes(DateTimeOffset now)
    {
        if (KeptInvoiced > 0)
            yield return $"{KeptInvoiced} faturalanmış siparişin tutarları, ürün satırları ve birim fiyatları korundu; yalnız alıcı ve adres bilgileri aktarıldı.";
        if (FilledInvoiced > 0)
            yield return $"{FilledInvoiced} faturalanmış siparişin panelde 0 TL görünen tutarları ve birim fiyatları dosyadan dolduruldu.";
        if (MissingAmounts.Count > 0)
            yield return $"{MissingAmounts.Count} siparişin 'Total' ya da 'Discount Amount' değeri dosyada yok; tutarları ve birim fiyatları değiştirilmedi: {Names(MissingAmounts)}. İndirim yoksa hücreye 0.00 yazın.";
        var historical = ShopifyOrderHistoryPolicy.CountOrdersRequiringAllOrdersScope(Unmatched.Select(order => order.CreatedAt), now);
        if (historical > 0) yield return ShopifyOrderHistoryPolicy.HistoricalOrdersScopeNotice(historical);
        if (parsed.SkippedRows > 0) yield return $"{parsed.SkippedRows} boş veya sipariş numarası olmayan satır atlandı.";
        if (UnmatchedLines > 0) yield return $"{UnmatchedLines} ürün satırı mevcut sipariş satırlarıyla güvenle eşleşmedi.";
    }

    private static string Names(List<string> numbers) =>
        string.Join(", ", numbers.Take(MaximumNames)) + (numbers.Count > MaximumNames ? $" ve {numbers.Count - MaximumNames} sipariş daha" : "");
}
