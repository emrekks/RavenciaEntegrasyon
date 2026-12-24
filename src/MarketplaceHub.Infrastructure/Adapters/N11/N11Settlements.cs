using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Adapters.N11;

// Hakediş: SOAP SettlementService (https://api.n11.com/ws/SettlementService.wsdl), read only. GetSettlementList gives a
// day's totals (settlementDate, remittanceDate, status, paymentAmount, deductionAmount, settlementAmount);
// GetSettlementDetail a day's order item lines. Days are Turkey's calendar days.
public sealed partial class N11HttpClient : IN11SettlementPort
{
    private const string SettlementService = "ws/settlementService/";
    internal const int SettlementPageSize = 100;

    public async Task<AdapterResult<RemoteSettlementDayPage>> GetSettlementDaysAsync(AdapterContext context, DateOnly start, DateOnly end, int page, CancellationToken cancellationToken)
    {
        var account = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (account is null) return CredentialMissing<RemoteSettlementDayPage>();
        var listed = await SendSoapAsync(account, SettlementService, "GetSettlementList",
            SoapElement("startDate", SettlementDate(start)) + SoapElement("endDate", SettlementDate(end)) + Paging(page), cancellationToken);
        if (!listed.IsSuccess) return AdapterResult<RemoteSettlementDayPage>.Failure(listed.Error!, listed.RateLimit);
        return AdapterResult<RemoteSettlementDayPage>.Success(N11SettlementMapper.Days(listed.Value!, page));
    }

    public async Task<AdapterResult<RemoteSettlementItemPage>> GetSettlementItemsAsync(AdapterContext context, DateOnly day, int page, CancellationToken cancellationToken)
    {
        var account = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (account is null) return CredentialMissing<RemoteSettlementItemPage>();
        var detail = await SendSoapAsync(account, SettlementService, "GetSettlementDetail", SoapElement("date", SettlementDate(day)) + Paging(page), cancellationToken);
        if (!detail.IsSuccess) return AdapterResult<RemoteSettlementItemPage>.Failure(detail.Error!, detail.RateLimit);
        return AdapterResult<RemoteSettlementItemPage>.Success(N11SettlementMapper.Items(detail.Value!, page));
    }

    // yyyy-MM-dd: n11 refused dd/MM/yyyy here ("startDate alanındaki tarih geçersizdir", 4 Nov 2026), unlike its other
    // SOAP services; the published PHP client (metineren/n11soap-api) sends yyyy-MM-dd too.
    internal static string SettlementDate(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Paging(int page) =>
        "<pagingData>" + SoapElement("currentPage", Math.Max(0, page).ToString(CultureInfo.InvariantCulture))
        + SoapElement("pageSize", SettlementPageSize.ToString(CultureInfo.InvariantCulture)) + "</pagingData>";
}

public static class N11SettlementMapper
{
    // The buyer's name and e-mail come on every line; they are not the payout's business and are never stored.
    private static readonly HashSet<string> Personal = new(StringComparer.OrdinalIgnoreCase) { "buyerName", "buyerEmail" };

    public static RemoteSettlementDayPage Days(XElement response, int page)
    {
        var items = response.Descendants().Where(x => x.Name.LocalName == "settlementList")
            .Select(element => new RemoteSettlementDay(
                Day(N11HttpClient.Child(element, "settlementDate")), Day(N11HttpClient.Child(element, "remittanceDate")), N11HttpClient.Child(element, "status"),
                DayTotal(element, "paymentAmount"), DayTotal(element, "deductionAmount"), DayTotal(element, "settlementAmount")))
            .ToList();
        return new(items, page, PageCount(response.Descendants().FirstOrDefault(x => x.Name.LocalName == "settlementListData"), page, items.Count));
    }

    // A line without an order item id, a settlement amount (what n11 pays for it, the payout's figure) or a payment
    // amount, or with a money field that is there but cannot be read, is not stored: it is listed in Skipped and the
    // day's other lines are kept. The commission rate, fees and discounts n11 leaves out are 0 (no such fee). The line's
    // day is the settlement day asked for, so it always has one.
    public static RemoteSettlementItemPage Items(XElement response, int page)
    {
        var detail = response.Descendants().FirstOrDefault(x => x.Name.LocalName == "settlementDetail");
        var summary = detail?.Descendants().FirstOrDefault(x => x.Name.LocalName == "settlement");
        var list = detail?.Descendants().FirstOrDefault(x => x.Name.LocalName == "orderItemSettlementDataList");
        var items = new List<RemoteSettlementItem>();
        var skipped = new List<RemoteSkippedFinanceRecord>();
        foreach (var element in list?.Descendants().Where(x => x.Name.LocalName == "orderItemSettlement") ?? [])
        {
            var id = N11HttpClient.Child(element, "orderItemId");
            var unreadable = false;
            decimal Read(string name)
            {
                var text = N11HttpClient.Child(element, name);
                if (string.IsNullOrWhiteSpace(text)) return 0m;
                if (RemoteJson.ParseDecimal(text) is { } value) return value;
                unreadable = true;
                return 0m;
            }
            var commission = Read("commission");
            var serviceFee = Read("serviceFee") + Read("serviceFeeVat");
            var adFee = Read("adFee") + Read("adFeeVat");
            var cargo = Read("cargoPrice");
            var discount = Read("sellerDiscount") + Read("sellerCouponDiscount");
            var deduction = Read("deductionAmount");
            var payment = Read("paymentAmount");
            var settlement = Read("settlementAmount");
            // D6: the line's paid amount is a main figure beside the settlement amount (the payout's sales total and the
            // commission come from it): a line without it is skipped as the Trendyol and Hepsiburada finance mappers skip
            // theirs, never stored with a made-up 0.
            var noAmount = unreadable || new[] { "settlementAmount", "paymentAmount" }.Any(name => string.IsNullOrWhiteSpace(N11HttpClient.Child(element, name)));
            if (id is null || noAmount)
            {
                skipped.Add(SkippedFinanceRecords.Skip(id, RawJson(element), N11HttpClient.Child(element, "orderNumber"), null, id is null, noAmount, false));
                continue;
            }
            items.Add(new(id, N11HttpClient.Child(element, "orderNumber"), commission, serviceFee, adFee, cargo, discount, deduction, payment, settlement,
                Date(N11HttpClient.Child(element, "completedDate")), Day(N11HttpClient.Child(element, "settlementDate")), Day(N11HttpClient.Child(element, "remittanceDate")),
                Day(N11HttpClient.Child(element, "paymentDate")), RawJson(element)));
        }
        return new(items, page, PageCount(list, page, items.Count + skipped.Count), N11HttpClient.Child(summary, "status"), skipped);
    }

    // The line's own fields as JSON, without the buyer's.
    internal static string RawJson(XElement element) =>
        JsonSerializer.Serialize(element.Elements().Where(x => !Personal.Contains(x.Name.LocalName) && !x.HasElements)
            .GroupBy(x => x.Name.LocalName).ToDictionary(group => group.Key, group => group.First().Value.Trim()));

    // Without n11's own page count a full page has a page after it and a short one is the last (B-2: no page count is not
    // "last page"); the handler's MaximumPages ends a walk that never does.
    private static int PageCount(XElement? container, int page, int rows)
    {
        var metadata = container?.Elements().FirstOrDefault(x => x.Name.LocalName is "metadata" or "pagingData");
        return int.TryParse(N11HttpClient.Child(metadata, "pageCount"), NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? count
            : page + (rows >= N11HttpClient.SettlementPageSize ? 2 : 1);
    }

    // A day total n11 leaves out is 0. A value that is there but cannot be read (O5: "1234,50", which the invariant
    // culture took as 123450) is a contract error for the list, never a made-up amount.
    internal static decimal Number(XElement element, string name)
    {
        var text = N11HttpClient.Child(element, name);
        if (string.IsNullOrWhiteSpace(text)) return 0m;
        return RemoteJson.ParseDecimal(text) ?? throw new JsonException($"N11 settlement field {name} is not a number.");
    }

    // A day total: 0 when n11 leaves it out, null when it is there but cannot be read. Unlike Number it never throws:
    // the day list only plans which days to read, and one unreadable total blocked the whole settlement sync.
    internal static decimal? DayTotal(XElement element, string name)
    {
        var text = N11HttpClient.Child(element, name);
        return string.IsNullOrWhiteSpace(text) ? 0m : RemoteJson.ParseDecimal(text);
    }

    // A calendar day as n11 writes it (dd/MM/yyyy, or yyyy-MM-dd); null when there is none or it cannot be read.
    internal static DateOnly? Day(string? value) => N11ReturnMapper.Date(value) is { } instant
        ? TurkeyTime.Day(instant)
        : null;

    private static DateTimeOffset? Date(string? value) => N11ReturnMapper.Date(value);
}
