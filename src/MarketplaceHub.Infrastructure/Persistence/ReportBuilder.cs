using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed record ReportPeriod(DateOnly From, DateOnly To, DateTimeOffset Start, DateTimeOffset End)
{
    public int Days => To.DayNumber - From.DayNumber + 1;
}

internal sealed record ReportCatalogNames(IReadOnlyDictionary<Guid, string> Brands, IReadOnlyDictionary<Guid, string> Categories);

internal sealed record ReportInput(
    ReportPeriod Period,
    string Granularity,
    TimeZoneInfo Timezone,
    IReadOnlyDictionary<Guid, ReportChannelView> Channels,
    IReadOnlyList<ReportOrderRow> Orders,
    IReadOnlyDictionary<Guid, ReportOrderExtra> OrderExtras,
    IReadOnlyList<ReportLineRow> Lines,
    IReadOnlyDictionary<Guid, ReportLineExtra> LineExtras,
    IReadOnlyList<ReportClaimRow> Claims,
    IReadOnlyList<ReportPackageRow> Packages,
    ReportCatalogNames Names,
    bool IncludesTest,
    ReportFinance? Finance = null,
    // By Hepsiburada, n11 or Pazarama order: the real commission its marketplace's own finance records net out to
    // (ReportMarketplaceCommissions); an order not here keeps its estimate.
    IReadOnlyDictionary<Guid, decimal>? OrderCommissions = null,
    // The parcels' desi for the platforms costed from their cargo tariffs (ReportParcelDesi).
    ReportDesiInput? Desi = null,
    // By Hepsiburada, n11 or Pazarama order: the cargo, service fee and withholding tax those same records charged
    // (ReportMarketplaceCharges); what is not here keeps its tariff estimate.
    IReadOnlyDictionary<Guid, ReportOrderCharges>? OrderCharges = null,
    // What an order costs each own store (Shopify); a store that is not here entered none and its costs are unknown.
    IReadOnlyDictionary<Guid, StoreOrderCosts>? StoreCosts = null,
    // The figures the shop typed for its marketplace stores (OwnStoreCosts); a store that is not here has the panel's estimates.
    IReadOnlyDictionary<Guid, OwnStoreCosts>? OwnCosts = null,
    // The Hepsiburada, n11 and Pazarama orders whose records already give a commission back (ReportCommissionRefunds).
    IReadOnlySet<Guid>? RefundedCommissions = null,
    // The moment the report is made, for the days a commission refund is waited for; null waits for none.
    DateTimeOffset? Now = null,
    // By Hepsiburada store: the service fee its recent records show (ReportLearnedFees); a store that is not here keeps the tariff's.
    IReadOnlyDictionary<Guid, ReportLearnedFee>? LearnedFees = null)
{
    // What the shop typed for the store, as every page of the period takes it: a Trendyol store whose statement is not read yet is costed
    // without it, since the sales report leaves such a store's costs out altogether (ReportCosts) and the order profit must agree.
    public OwnStoreCosts Own(Guid connectionId) =>
        OwnCosts?.GetValueOrDefault(connectionId) is { } typed
        && (!Channels.TryGetValue(connectionId, out var channel) || !OwnStoreCosts.LearnsCargo(channel.PlatformCode) || ReportCosts.StoreRead(Finance, connectionId))
            ? typed : OwnStoreCosts.None;
}

internal sealed class ReportOrderRow
{
    public Guid Id { get; init; }
    public Guid ConnectionId { get; init; }
    public string OrderNumber { get; init; } = "";
    public string Currency { get; init; } = "TRY";
    public string DerivedStatus { get; init; } = "";
    public decimal Amount { get; init; }
    // The same packages at their list price, before the marketplace's discounts (the order's own when none carries one).
    public decimal ListAmount { get; init; }
    // The order's own list price (cancelled packages included): a cancelled order's amount, as Trendyol shows it.
    public decimal OrderListAmount { get; init; }
    public decimal PackagesBack { get; init; }
    public decimal LineValue { get; init; }
    public decimal LineBack { get; init; }
    public DateTimeOffset RealAt { get; init; }
    public DateTimeOffset OrderedAt { get; init; }
    public DateTimeOffset? ShipmentDueAt { get; init; }
    // Trendyol's storefront ("TR", or a cross-border one such as "SA", "AZ"); null for other marketplaces.
    public string? StoreFrontCode { get; init; }
    // False for a Trendyol micro-export order whose return Trendyol's statement has not recorded: nothing of it counts back.
    public bool ReturnBooked { get; init; } = true;
    // Product lines the marketplace listed in the order's current packages that the panel could not read
    // (ShipmentPackage.UnreadableLineCount): the order's units and costs are short, so it is marked in the report.
    public int UnreadableLines { get; init; }
}

internal sealed class ReportOrderExtra
{
    public Guid Id { get; init; }
    public string? CityName { get; init; }
    public string? City { get; init; }
    public string? ShippingCity { get; init; }
    public string? Province { get; init; }
    public string? DistrictName { get; init; }
    public string? District { get; init; }
    public string? ShippingDistrict { get; init; }
    public string? Town { get; init; }
    public string? ShippingTown { get; init; }
    public string? CustomerKey { get; init; }
    public string? CountryCode { get; init; }
    // The country as Shopify writes it on the address: its English name, or a code from the order file.
    public string? CountryName { get; init; }
    // The order was built from a return claim and no full order read has completed it yet (the RETURN_CLAIM mark,
    // TrendyolJsonMapper.IsReturnClaimReadModelSnapshot).
    public bool ClaimBuilt { get; init; }
    // Of an order whose package is marked SameDayShipping: the fields (TrendyolPlatformFee.SnapshotFields) its platform service fee is told by (TrendyolPlatformFee.Of).
    public string? SameDaySnapshot { get; init; }
    // The payment gateways a Shopify order names, a JSON array of names: what its payment cost is told by (StoreOrderCosts).
    public string? PaymentGateways { get; init; }
}

internal sealed class ReportLineRow
{
    public Guid Id { get; init; }
    public Guid OrderId { get; init; }
    public Guid? VariantId { get; init; }
    public Guid? ProductId { get; init; }
    public Guid? BrandId { get; init; }
    public Guid? CategoryId { get; init; }
    public string Title { get; init; } = "";
    public string Sku { get; init; } = "";
    public string? Barcode { get; init; }
    public decimal UnitPrice { get; init; }
    // The marketplace's own discount per unit (OrderLine.PlatformDiscount), 0 when unknown: part of the seller's revenue.
    public decimal PlatformDiscount { get; init; }
    // The marketplace's own word for the line's state (ReportCosts.NeverDelivered).
    public string? RawStatus { get; init; }
    public decimal OrderedQuantity { get; init; }
    public decimal CancelledQuantity { get; init; }
    public decimal ReturnedQuantity { get; init; }
    public decimal AcceptedReturnQuantity { get; init; }
    public decimal? CostPrice { get; init; }
    // The line's VAT rate in percent (10 for 10 %); its price includes it.
    public decimal VatRate { get; init; }
    // The desi entered on the product, as the line kept it at the sale, else the variant's current one (null: none entered).
    // CostPrice is read the same way (OrderLineCostSnapshot).
    public decimal? Desi { get; init; }
}

internal sealed class ReportLineExtra
{
    public Guid Id { get; init; }
    public string? CommissionType { get; init; }
    public string? Commission { get; init; }
    public string? CommissionRate { get; init; }
    public string? Komisyon { get; init; }
    public string? CancelReason { get; init; }
    // The line's list price per unit when the marketplace sent it (Trendyol lineGrossAmount), else null.
    public decimal? ListUnitPrice { get; init; }
}

internal sealed class ReportClaimRow
{
    // A claim that is no return (ReturnCustomerRequestPolicy.CountsAsReturn): an exchange not closed with a refund.
    public bool Exchange { get; init; }
    // The customer asked for an exchange (CustomerRequest CHANGE), counted apart for information.
    public bool ExchangeRequest { get; init; }
    // An exchange marked made (ResolvedWith CHANGE, the owner's mark on a Trendyol claim Trendyol answered Rejected).
    public bool ExchangeMade { get; init; }
    public Guid OrderId { get; init; }
    public Guid ConnectionId { get; init; }
    public ReturnClaimStatus Status { get; init; }
    // When the marketplace accepted the return: its own date, or an accepted claim's last change where it gave none.
    public DateTimeOffset? AcceptedAt { get; init; }
    public string? ReasonCode { get; init; }
    public string? ReasonText { get; init; }
}

internal sealed class ReportPackageRow
{
    public Guid Id { get; init; }
    public Guid OrderId { get; init; }
    // The marketplace's number of the package.
    public string? Number { get; init; }
    public string? CargoProvider { get; init; }
    public ShipmentPackageStatus Status { get; init; }
    // The package's own amount as read; ReportsService.PackageRowsAsync replaces it with ReportBuilder.PackageAmount.
    public decimal Amount { get; set; }
    // The package's lines at their unit price (allocated less cancelled units), the order's total, the other priced live
    // packages' amounts and the order's live packages (all, and those stored without an amount): PackageAmount.
    public decimal AllocatedAmount { get; init; }
    public decimal OrderAmount { get; init; }
    public decimal PricedSiblingsAmount { get; init; }
    public int LivePackages { get; init; }
    public int UnpricedPackages { get; init; }
    public MarketplaceInvoiceStatus MarketplaceInvoiceStatus { get; init; }
    public string? ManualInvoiceStatus { get; init; }
    public bool PanelInvoiced { get; init; }
    // The store's "Fatura Takibi" is off and the panel holds no invoice for the package (ReportInvoiceTracking.MarkOutsidePanelAsync).
    public bool OutsidePanel { get; set; }
    public DateTimeOffset? ShippedAt { get; init; }
    public DateTimeOffset? DeliveredAt { get; init; }
}

// Buckets of the time series, the test-store rule, the address and commission readings.
public static class ReportBuckets
{
    public const string Day = "day";
    public const string Week = "week";
    public const string Month = "month";

    // A chosen granularity, or one that keeps the chart readable: days up to two months, weeks up to half a year.
    public static string? Resolve(string? requested, DateOnly from, DateOnly to)
    {
        var value = requested?.Trim().ToLowerInvariant();
        if (value is Day or Week or Month) return value;
        if (!string.IsNullOrEmpty(value)) return null;
        var days = to.DayNumber - from.DayNumber + 1;
        return days <= 62 ? Day : days <= 190 ? Week : Month;
    }

    public static DateOnly Start(DateOnly day, string granularity) => granularity switch
    {
        Week => day.AddDays(-(((int)day.DayOfWeek + 6) % 7)),
        Month => new DateOnly(day.Year, day.Month, 1),
        _ => day
    };

    public static IEnumerable<DateOnly> Starts(DateOnly from, DateOnly to, string granularity)
    {
        for (var start = Start(from, granularity); start <= to; start = granularity switch { Week => start.AddDays(7), Month => start.AddMonths(1), _ => start.AddDays(1) })
            yield return start;
    }

    // Only a production store is a real one; a stage, sandbox or test store holds test orders.
    public static bool IsTestEnvironment(string? environment) => !string.Equals(environment?.Trim(), "PRODUCTION", StringComparison.OrdinalIgnoreCase);

    public const string Turkey = "TR";

    // Where an order goes, as an ISO 3166-1 alpha-2 code. A Trendyol cross-border storefront's order (SA, AZ, BG…) goes
    // to that country although its address is Trendyol's export depot in Istanbul; otherwise the address's country,
    // Turkey when it gives none.
    public static string Country(string? storeFrontCode, string? addressCountryCode)
    {
        static string? Code(string? value) => value?.Trim().ToUpperInvariant() is { Length: 2 } code && code.All(char.IsAsciiLetterUpper) ? code : null;
        return Code(storeFrontCode) is { } storefront && storefront != Turkey ? storefront : Code(addressCountryCode) ?? Turkey;
    }

    // A Trendyol order built from a return claim whose storefront no read has named: getClaims carries no storefront and a
    // cross-border order's address is Trendyol's Istanbul export depot, so where it went is unknown (not Turkey, not abroad).
    public const string UnknownCountry = TurkishProvinces.Unknown;

    public static string Country(string platformCode, string? storeFrontCode, string? addressCountryCode, bool claimBuilt) =>
        platformCode == PlatformCodes.Trendyol && string.IsNullOrWhiteSpace(storeFrontCode) && claimBuilt ? UnknownCountry : Country(storeFrontCode, addressCountryCode);

    // A Shopify address carries the country's name ("Germany") or its code (the order file): Turkey when it gives none, as
    // on the other stores; one that names no country the panel knows is unknown, never Turkey.
    public static string NamedCountry(string? country)
    {
        var name = country?.Trim();
        if (name is null or "") return Turkey;
        return name.Length == 2 ? Country(null, name) : CountryCodes.Value.GetValueOrDefault(name, UnknownCountry);
    }

    // The country codes by their English names and the panel's Turkish ones.
    private static readonly Lazy<Dictionary<string, string>> CountryCodes = new(ReadCountryCodes);

    private static Dictionary<string, string> ReadCountryCodes()
    {
        var codes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Turkey"] = Turkey, ["Turkiye"] = Turkey };
        foreach (var (code, name) in CountryNames) codes.TryAdd(name, code);
        foreach (var region in CultureInfo.GetCultures(CultureTypes.SpecificCultures).Select(culture => new RegionInfo(culture.Name)).Where(region => region.TwoLetterISORegionName.All(char.IsAsciiLetterUpper)))
            codes.TryAdd(region.EnglishName, region.TwoLetterISORegionName);
        return codes;
    }

    // An order that went to another country; an unknown country is neither Turkey nor abroad, and its sale carries VAT as
    // in Turkey.
    public static bool Abroad(string country) => country != Turkey && country != UnknownCountry;

    private static readonly Dictionary<string, string> CountryNames = new(StringComparer.Ordinal)
    {
        ["TR"] = "Türkiye",
        ["SA"] = "Suudi Arabistan",
        ["AE"] = "Birleşik Arap Emirlikleri",
        ["AZ"] = "Azerbaycan",
        ["BG"] = "Bulgaristan",
        ["RO"] = "Romanya",
        ["GR"] = "Yunanistan",
        ["QA"] = "Katar",
        ["KW"] = "Kuveyt",
        ["BH"] = "Bahreyn",
        ["OM"] = "Umman",
        ["DE"] = "Almanya",
        ["NL"] = "Hollanda",
        ["BE"] = "Belçika",
        ["FR"] = "Fransa",
        ["AT"] = "Avusturya",
        ["CH"] = "İsviçre",
        ["GB"] = "Birleşik Krallık",
        ["US"] = "Amerika Birleşik Devletleri",
        ["HU"] = "Macaristan",
        ["CZ"] = "Çekya",
        ["SK"] = "Slovakya",
        ["PL"] = "Polonya",
        ["HR"] = "Hırvatistan",
        ["SI"] = "Slovenya",
        ["CY"] = "Kıbrıs",
        ["GE"] = "Gürcistan",
        ["IQ"] = "Irak",
        ["KZ"] = "Kazakistan",
        ["UZ"] = "Özbekistan",
        ["UA"] = "Ukrayna",
        ["MD"] = "Moldova",
        ["RS"] = "Sırbistan",
        ["BA"] = "Bosna-Hersek",
        ["MK"] = "Kuzey Makedonya",
        ["AL"] = "Arnavutluk",
        ["XK"] = "Kosova",
        ["IT"] = "İtalya",
        ["ES"] = "İspanya",
        ["SE"] = "İsveç",
        ["DK"] = "Danimarka",
        ["NO"] = "Norveç",
        ["LY"] = "Libya",
        ["EG"] = "Mısır",
        ["JO"] = "Ürdün",
        ["LB"] = "Lübnan"
    };

    public static string CountryName(string code) => CountryNames.GetValueOrDefault(code, code);

    // The cargo company as one name whatever marketplace wrote it, the one rule every list uses (CargoCompanies).
    public static string? CargoCompany(string? raw) => CargoCompanies.Name(raw);

    // The first of the address's city fields that names a province.
    public static string? Province(params string?[] candidates)
    {
        foreach (var candidate in candidates)
            if (TurkishProvinces.Normalize(candidate) is { } province) return province;
        return null;
    }

    // A district as written, trimmed and in Turkish title case ("KADIKÖY" -> "Kadıköy"); null when none is given.
    public static string? District(params string?[] candidates)
    {
        var tr = CultureInfo.GetCultureInfo("tr-TR");
        foreach (var candidate in candidates)
        {
            var value = candidate?.Trim();
            if (string.IsNullOrEmpty(value) || value.All(char.IsDigit)) continue;
            return string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Select(word => word.Length == 1 ? word.ToUpper(tr) : char.ToUpper(word[0], tr) + word[1..].ToLower(tr)));
        }
        return null;
    }

    // The commission of a line's kept units, estimated from what the marketplace sent on the line, or null when it
    // sent nothing usable. A rate (Trendyol "commission", n11 "commissionRate", PTT AVM "Komisyon") is taken of the
    // kept units' paid amount; Hepsiburada's "commission" amount is per unit (live: a 2 x 273 TL line at rate 18 carries
    // 49.14, 18% of one unit), so it counts once for every kept unit. Hepsiburada's amount and rate are without VAT: its
    // commission records charge 20 % VAT on top (live, all 107 Commission records of Sep-Nov 2026: exactly 1.20 x the
    // line's amount, 232.02 on the line, 278.42 charged), as Trendyol's, n11's and PTT AVM's rates already include it.
    public static decimal? EstimatedCommission(string platformCode, string? commissionType, string? commission, string? commissionRate, string? komisyon,
        decimal keptAmount, decimal keptUnits)
    {
        if (keptUnits <= 0) return 0m;
        switch (platformCode)
        {
            case PlatformCodes.Trendyol:
                return Rate(commission) is { } trendyolRate ? MoneyRounding.Round(keptAmount * trendyolRate / 100m) : null;
            case PlatformCodes.Hepsiburada:
                if (commissionType == "object" && Number(commission) is { } amount && amount >= 0)
                    return MoneyRounding.Round(amount * keptUnits * HepsiburadaCommissionVat);
                return Rate(commissionRate) is { } hepsiburadaRate ? MoneyRounding.Round(keptAmount * hepsiburadaRate / 100m * HepsiburadaCommissionVat) : null;
            case PlatformCodes.N11:
                return Rate(commissionRate) is { } n11Rate ? MoneyRounding.Round(keptAmount * n11Rate / 100m) : null;
            case PlatformCodes.PttAvm:
                return Rate(komisyon) is { } pttRate ? MoneyRounding.Round(keptAmount * pttRate / 100m) : null;
            default:
                return null;
        }
    }

    internal const decimal HepsiburadaCommissionVat = 1.20m;

    private static decimal? Rate(string? value) => Number(value) is { } rate && rate > 0 && rate <= 100 ? rate : null;

    private static decimal? Number(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        // "21.5" and "20,5" are both a decimal; no marketplace sends a thousands separator in a rate or line amount.
        var text = value.Trim().TrimEnd('%').Trim();
        if (text.Contains(',') && !text.Contains('.')) text = text.Replace(',', '.');
        return decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) ? number : null;
    }
}

internal static class ReportBuilder
{
    internal const string Unknown = TurkishProvinces.Unknown;
    private const string Try = "TRY";
    private const int TopCount = 20;
    // Trendyol's seller score guidance: cancelling more than 2% of orders hurts the store.
    private const decimal CancelWarningRate = 0.02m;

    // The variants whose stock the report shows (the best sellers), so stock is read for those only.
    public static Guid[] StockCandidates(ReportInput input) =>
        Products(Facts(input).Orders, input.Names)
            .Where(x => x.VariantId != null)
            .OrderByDescending(x => x.SoldQuantity - x.ReturnedQuantity)
            .Take(TopCount * 5)
            .Select(x => x.VariantId!.Value)
            .ToArray();

    public static ReportSalesView Build(ReportInput input, ReportInput previous, IReadOnlyDictionary<Guid, decimal> stock)
    {
        var (orders, cancelled) = Facts(input);
        var (previousOrders, previousCancelled) = Facts(previous);
        var summary = Summary(orders, cancelled) with { ExchangeClaims = ExchangeClaims(input, orders) };
        var previousSummary = Summary(previousOrders, previousCancelled) with { ExchangeClaims = ExchangeClaims(previous, previousOrders) };
        var lines = orders.SelectMany(order => order.Lines.Select(line => (order, line))).ToList();
        var (products, rising, falling) = Movers(Products(orders, input.Names), Products(previousOrders, previous.Names), stock);

        var commission = CommissionView(orders, summary.NetRevenue);
        var cost = CostView(orders);
        var platforms = Groups(orders, order => order.PlatformCode, order => order.PlatformCode, _ => false,
            group => Groups(group, order => order.Order.ConnectionId.ToString("D"), order => input.Channels.TryGetValue(order.Order.ConnectionId, out var channel) ? channel.DisplayName : "?",
                order => input.Channels.TryGetValue(order.Order.ConnectionId, out var channel) && channel.IsTest, null, null), null);
        var cities = CityGroups(orders);
        var geography = new ReportGeographyView(CountryGroups(orders), CityGroups(previousOrders), CountryGroups(previousOrders),
            orders.Count(order => ReportBuckets.Abroad(order.Country)));
        var brands = LineGroups(lines, line => line.Row.BrandId is { } id && input.Names.Brands.TryGetValue(id, out var name) ? name : null);
        var categories = LineGroups(lines, line => line.Row.CategoryId is { } id && input.Names.Categories.TryGetValue(id, out var name) ? name : null);

        var validClaims = input.Claims.Where(x => !x.Exchange && x.Status is not (ReturnClaimStatus.Rejected or ReturnClaimStatus.Cancelled)).ToList();
        var reasons = Reasons(validClaims.Select(claim => ClaimReason(input.Channels.TryGetValue(claim.ConnectionId, out var channel) ? channel.PlatformCode : null, claim.ReasonCode, claim.ReasonText)));

        var stockView = StockView(products, stock, input.Period.Days);
        var costs = ReportCosts.Build(input, orders);
        var notes = Notes(summary, commission, cost, orders, cancelled, input);
        notes.AddRange(ReportCosts.Notes(costs, input, orders));
        var view = new ReportSalesView(
            input.Period.From, input.Period.To, previous.Period.From, previous.Period.To, input.Granularity, input.IncludesTest, default,
            summary, previousSummary, commission, cost, platforms, cities,
            Series(orders, cancelled, input.Period, input.Granularity), Series(previousOrders, previousCancelled, previous.Period, input.Granularity),
            products.OrderByDescending(x => x.SoldQuantity).ThenBy(x => x.Title, StringComparer.Ordinal).Take(TopCount).ToList(),
            products.Where(x => x.ReturnedQuantity > 0).OrderByDescending(x => x.ReturnedQuantity).ThenBy(x => x.Title, StringComparer.Ordinal).Take(TopCount).ToList(),
            brands, categories, reasons,
            Cancellations(orders, cancelled),
            Cargo(orders, input.Packages),
            Heatmap(orders, input.Timezone),
            Customers(orders),
            Invoices(orders, input.Packages),
            stockView,
            [],
            notes,
            costs,
            geography,
            orders.GroupBy(order => order.PlatformCode, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => new ReportPlatformHeatmapView(group.Key, Heatmap(group.ToList(), input.Timezone))).ToList(),
            rising, falling,
            new ReportPreviousAccountView(CommissionView(previousOrders, previousSummary.NetRevenue), CostView(previousOrders), ReportCosts.Build(previous, previousOrders)));
        return view;
    }

    // Turkey's provinces (orders going abroad left out), each with its districts and platforms.
    private static List<ReportGroupView> CityGroups(IReadOnlyList<OrderFact> orders) =>
        Groups(orders.Where(order => order.Country == ReportBuckets.Turkey).ToList(), order => order.City ?? Unknown, order => order.City ?? Unknown, _ => false,
            group => Groups(group, order => Fold(order.District), order => order.District ?? Unknown, _ => false, null, null),
            group => Groups(group, order => order.PlatformCode, order => order.PlatformCode, _ => false, null, null));

    // Every order by the country it goes to, each with its platforms.
    private static List<ReportGroupView> CountryGroups(IReadOnlyList<OrderFact> orders) =>
        Groups(orders, order => order.Country, order => ReportBuckets.CountryName(order.Country), _ => false, null,
            group => Groups(group, order => order.PlatformCode, order => order.PlatformCode, _ => false, null, null));

    // The exchange requests (not rejected, unless marked made, nor cancelled) of the period's non-cancelled orders, for
    // information (owner, 18 Nov 2026): a Hepsiburada one is no return, a Trendyol one stays among the returns.
    private static int ExchangeClaims(ReportInput input, IReadOnlyList<OrderFact> orders)
    {
        var ids = orders.Select(order => order.Order.Id).ToHashSet();
        // A Trendyol exchange marked made answers Rejected (ExchangeMade): counted here, never as a refused return.
        return input.Claims.Count(x => x.ExchangeRequest && ids.Contains(x.OrderId) && x.Status != ReturnClaimStatus.Cancelled && (x.Status != ReturnClaimStatus.Rejected || x.ExchangeMade));
    }

    // The period's non-cancelled orders with their units, money and buckets, and the cancelled ones apart.
    internal static (List<OrderFact> Orders, List<CancelledFact> Cancelled) Facts(ReportInput input)
    {
        var cancelledStatuses = DashboardRevenuePolicy.CancelledStatuses;
        var returnedStatuses = DashboardRevenuePolicy.ReturnedStatuses;
        var linesByOrder = input.Lines.GroupBy(x => x.OrderId).ToDictionary(x => x.Key, x => x.ToList());
        var claimsByOrder = input.Claims.Where(x => !x.Exchange && x.Status is not (ReturnClaimStatus.Rejected or ReturnClaimStatus.Cancelled))
            .GroupBy(x => x.OrderId).ToDictionary(x => x.Key, x => x.Count());
        var awaiting = ReportCommissionRefunds.Awaiting(input);
        var orders = new List<OrderFact>();
        var cancelled = new List<CancelledFact>();
        var salePackages = TrendyolPlatformFee.SalePackages(input);
        foreach (var order in input.Orders)
        {
            var platform = input.Channels.TryGetValue(order.ConnectionId, out var channel) ? channel.PlatformCode : "?";
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(order.RealAt, input.Timezone).DateTime);
            var rows = linesByOrder.GetValueOrDefault(order.Id) ?? [];
            if (cancelledStatuses.Contains(order.DerivedStatus))
            {
                var reason = rows.Select(line => input.LineExtras.GetValueOrDefault(line.Id)?.CancelReason).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
                var cancelledTry = string.IsNullOrWhiteSpace(order.Currency) || order.Currency.Trim().ToUpperInvariant() == Try;
                // At its list price, as Trendyol's sales report shows cancellations (7-13 Sep 2026: 875 + 1,050 + 850 + 525 + 799).
                var linePrice = rows.Sum(x => x.UnitPrice * x.OrderedQuantity);
                cancelled.Add(new(order, platform, day, rows.Sum(x => x.OrderedQuantity), reason, cancelledTry ? Math.Max(order.OrderListAmount, linePrice) : 0m));
                continue;
            }
            var returnedOrder = order.ReturnBooked && returnedStatuses.Contains(order.DerivedStatus);
            var currency = string.IsNullOrWhiteSpace(order.Currency) ? Try : order.Currency.Trim().ToUpperInvariant();
            var isTry = currency == Try;
            var linesBack = order.LineValue > 0 ? order.Amount * order.LineBack / order.LineValue : 0m;
            var returnedAmount = order.PackagesBack > linesBack ? order.PackagesBack : linesBack;
            var kept = returnedOrder ? 0m : Math.Max(0m, order.Amount - returnedAmount);
            var back = returnedOrder ? order.Amount : Math.Min(returnedAmount, order.Amount);
            // The same part of the order at its list price.
            var listAmount = Math.Max(order.ListAmount, order.Amount);
            var backList = order.Amount > 0 ? MoneyRounding.Round(back * listAmount / order.Amount) : 0m;
            // A line's money is its share of the order's revenue: what the customer paid plus the marketplace's own discount,
            // the price the marketplace also takes its commission on (LineValue is on the same base).
            var scale = order.LineValue > 0 ? order.Amount / order.LineValue : 0m;
            var lines = new List<LineFact>();
            var own = input.Own(order.ConnectionId);
            foreach (var line in rows)
            {
                var active = Math.Max(0m, line.OrderedQuantity - line.CancelledQuantity);
                var lineBack = OrderLineReturnPolicy.ReturnedUnits(active, returnedOrder, line.ReturnedQuantity, line.AcceptedReturnQuantity);
                var paidUnit = isTry ? scale * (line.UnitPrice + line.PlatformDiscount) : 0m;
                var keptUnits = active - lineBack;
                var extra = input.LineExtras.GetValueOrDefault(line.Id);
                var commission = isTry && extra is not null
                    ? ReportBuckets.EstimatedCommission(platform, extra.CommissionType, extra.Commission, extra.CommissionRate, extra.Komisyon, paidUnit * keptUnits, keptUnits)
                    : null;
                // Without a rate on the line: the rate the shop typed for the store (OwnStoreCosts).
                var typed = isTry && commission is null ? own.Commission(paidUnit * keptUnits) : null;
                lines.Add(new(line, active, lineBack, paidUnit, commission ?? typed, extra?.CancelReason, extra?.ListUnitPrice ?? 0m, typed is not null));
            }
            // The real commission of a Hepsiburada, n11 or Pazarama order whose own finance records were read
            // (ReportMarketplaceCommissions), net of what was given back, replaces the estimate on its lines, shared over
            // them by what each line kept (paid unit price × kept units: the net is what was left after the returns, so a
            // returned unit carries none of it, scan C-9). Pazarama sends no commission on the order at all (live: 625 − 75 commission − 5.68
            // withholding − 112.33 cargo − 8.28 fee = 423.71, its allowance). The estimate is kept beside it.
            // A return accepted in the last 30 days whose refund is not recorded yet: the net above still holds the returned part.
            var refundAwaited = back > 0m && awaiting.Contains(order.Id) && input.RefundedCommissions?.Contains(order.Id) != true;
            decimal? estimate = null;
            var (real, recorded) = (false, false);
            if (isTry && ReportMarketplaceCommissions.ReadsOrderCommission(platform) && input.OrderCommissions is { } read && read.TryGetValue(order.Id, out var net))
            {
                estimate = lines.Any(fact => fact.Commission is not null) ? lines.Sum(fact => fact.Commission ?? 0m) : null;
                (real, recorded) = (!refundAwaited, true);
                if (refundAwaited) net *= ReportCommissionRefunds.KeptShare(lines);
                var basis = lines.Sum(fact => fact.KeptAmount);
                lines = lines.Select(fact => fact with
                {
                    Commission = MoneyRounding.Round(net * (basis > 0 ? fact.KeptAmount / basis : 1m / lines.Count)),
                    TypedCommission = false
                }).ToList();
            }
            var extras = input.OrderExtras.GetValueOrDefault(order.Id);
            var country = PlatformProfile.TryOf(platform)?.AddressNamesCountry == true && string.IsNullOrWhiteSpace(extras?.CountryCode) ? ReportBuckets.NamedCountry(extras?.CountryName)
                : ReportBuckets.Country(platform, order.StoreFrontCode, extras?.CountryCode, extras?.ClaimBuilt == true);
            var domestic = country == ReportBuckets.Turkey;
            var city = extras is null || !domestic ? null : ReportBuckets.Province(extras.CityName, extras.City, extras.ShippingCity, extras.Province);
            var district = extras is null || city is null ? null : ReportBuckets.District(extras.DistrictName, extras.District, extras.ShippingDistrict, extras.Town, extras.ShippingTown);
            orders.Add(new(order, platform, currency, day, city, district, extras?.CustomerKey, isTry ? order.Amount : 0m, isTry ? back : 0m, isTry ? kept : 0m, lines,
                claimsByOrder.GetValueOrDefault(order.Id), country, isTry ? backList : 0m, real, real ? estimate : null,
                [.. salePackages(order).Select(TrendyolPlatformFee.Of(extras?.SameDaySnapshot, order.StoreFrontCode, order.OrderedAt).Of)])
            { RefundAwaited = refundAwaited, RecordedRefundAwaited = refundAwaited && recorded });
        }
        return (orders, cancelled);
    }

    private static ReportSummaryView Summary(IReadOnlyList<OrderFact> orders, IReadOnlyList<CancelledFact> cancelled)
    {
        var sold = Sold(orders);
        var back = Back(orders);
        var priced = orders.Count(x => x.Amount > 0);
        var gross = orders.Sum(x => x.Amount);
        // The list price of the same orders (Amount is zero for another currency); never below what was paid.
        var list = orders.Where(x => x.Amount > 0).Sum(x => Math.Max(x.Order.ListAmount, x.Amount));
        // İptal Oranı over every unit ordered, cancelled ones included, as Trendyol's sales report has it (7-13 Sep 2026: 8
        // cancelled of 113 units, 7.08 %). İade Oranı is ReturnRate, the same formula as on every group and product.
        var cancelledUnits = cancelled.Sum(x => x.Quantity) + orders.SelectMany(x => x.Lines).Sum(x => Math.Max(0m, x.Row.CancelledQuantity));
        var ordered = sold + cancelledUnits;
        return new(orders.Count, cancelled.Count, Rate(cancelledUnits, ordered), sold, back, sold - back, orders.Sum(x => x.Claims), ReturnRate(back, sold),
            priced, gross, orders.Sum(x => x.Back), orders.Sum(x => x.Kept), priced > 0 ? MoneyRounding.Round(gross / priced) : null,
            orders.Count(x => x.City is null && x.Country == ReportBuckets.Turkey), orders.Count(x => x.Amount <= 0 && x.Currency == Try), orders.Count(x => x.Currency != Try),
            list, list - gross, orders.Sum(x => x.BackList),
            orders.SelectMany(x => x.Lines).Where(x => x.Active > 0).Select(x => x.Row.VariantId?.ToString("D") ?? $"sku:{x.Row.Sku.Trim()}").Distinct(StringComparer.Ordinal).Count(),
            MoneyRounding.Round(orders.SelectMany(x => x.Lines).Sum(ReportCosts.VatFree)));
    }

    private static ReportCommissionView CommissionView(IReadOnlyList<OrderFact> orders, decimal netRevenue)
    {
        var lines = orders.SelectMany(x => x.Lines).Where(x => x.Commission is not null).ToList();
        var covered = MoneyRounding.Round(lines.Sum(x => x.KeptAmount));
        var commission = MoneyRounding.Round(lines.Sum(x => x.Commission!.Value));
        return new(covered, netRevenue > 0 ? PercentRounding.Rate(Math.Min(1m, covered / netRevenue)) : null, commission, covered - commission, covered > 0 ? PercentRounding.Rate(commission / covered) : null);
    }

    private static ReportCostView CostView(IReadOnlyList<OrderFact> orders)
    {
        decimal kept = 0m, keptRevenue = 0m, costed = 0m, costTotal = 0m, costedRevenue = 0m, costedSales = 0m, profitUnits = 0m, profitRevenue = 0m, profitCost = 0m, profitCommission = 0m;
        var variants = new HashSet<Guid>();
        // Only orders with an amount: an order read without one adds nothing to the revenue (Net Ciro, ReportCosts and
        // ReportOrderProfit leave it out too), so its units and cost would take its cost off a sale the account never counted.
        foreach (var line in orders.Where(x => x.Currency == Try && x.Amount > 0).SelectMany(x => x.Lines))
        {
            // GrossSales counts a returned line's sale too; CostedSales does the same over the lines with a cost.
            if (line.Active > 0 && line.Row.CostPrice is > 0) costedSales += line.PaidUnitPrice * line.Active;
            if (line.KeptUnits <= 0) continue;
            kept += line.KeptUnits;
            keptRevenue += line.KeptAmount;
            if (line.Row.CostPrice is not > 0) continue;
            var lineCost = line.Row.CostPrice.Value * line.KeptUnits;
            costed += line.KeptUnits;
            costTotal += lineCost;
            costedRevenue += line.KeptAmount;
            if (line.Row.VariantId is { } variantId) variants.Add(variantId);
            if (line.Commission is not { } commission) continue;
            profitUnits += line.KeptUnits;
            profitRevenue += line.KeptAmount;
            profitCost += lineCost;
            profitCommission += commission;
        }
        var grossProfit = costedRevenue - costTotal;
        var netProfit = profitRevenue - profitCost - profitCommission;
        return new(kept, costed, kept > 0 ? PercentRounding.Rate(costed / kept) : null, MoneyRounding.Round(costTotal), MoneyRounding.Round(costedRevenue), MoneyRounding.Round(grossProfit),
            costedRevenue > 0 ? PercentRounding.Rate(grossProfit / costedRevenue) : null,
            profitUnits, kept > 0 ? PercentRounding.Rate(profitUnits / kept) : null, MoneyRounding.Round(profitRevenue), MoneyRounding.Round(profitCost), MoneyRounding.Round(profitCommission),
            MoneyRounding.Round(netProfit), profitRevenue > 0 ? PercentRounding.Rate(netProfit / profitRevenue) : null, variants.Count, MoneyRounding.Round(costedSales), MoneyRounding.Round(keptRevenue));
    }

    // Order-level buckets (platform, store, city, district): every order falls in exactly one, so they add up.
    private static List<ReportGroupView> Groups(IEnumerable<OrderFact> orders, Func<OrderFact, string> key, Func<OrderFact, string> label, Func<OrderFact, bool> isTest,
        Func<IEnumerable<OrderFact>, List<ReportGroupView>>? children, Func<IEnumerable<OrderFact>, List<ReportGroupView>>? split) =>
        orders.GroupBy(key, StringComparer.Ordinal)
            .Select(group =>
            {
                var rows = group.ToList();
                var name = label(rows[0]);
                var lines = rows.SelectMany(x => x.Lines).ToList();
                return new ReportGroupView(group.Key, name, name != Unknown, isTest(rows[0]), rows.Count, Sold(rows), Back(rows), rows.Sum(x => x.Claims), ReturnRate(Back(rows), Sold(rows)),
                    rows.Count(x => x.Amount > 0), rows.Sum(x => x.Amount), rows.Sum(x => x.Kept),
                    MoneyRounding.Round(lines.Sum(x => x.Commission ?? 0m)), MoneyRounding.Round(lines.Where(x => x.Commission is not null).Sum(x => x.KeptAmount)),
                    children?.Invoke(rows) ?? [], split?.Invoke(rows) ?? []);
            })
            .OrderBy(x => x.Known ? 0 : 1).ThenByDescending(x => x.SoldQuantity).ThenBy(x => x.Label, StringComparer.Ordinal)
            .ToList();

    // Line-level buckets (brand, category): an order with lines of two brands counts once in each.
    private static List<ReportGroupView> LineGroups(IReadOnlyList<(OrderFact Order, LineFact Line)> lines, Func<LineFact, string?> name) =>
        lines.GroupBy(x => name(x.Line) ?? Unknown, StringComparer.Ordinal)
            .Select(group =>
            {
                var rows = group.ToList();
                var sold = rows.Sum(x => x.Line.Active);
                var back = rows.Sum(x => x.Line.Back);
                return new ReportGroupView(group.Key, group.Key, group.Key != Unknown, false, rows.Select(x => x.Order.Order.Id).Distinct().Count(), sold, back,
                    rows.Select(x => x.Order).Distinct().Sum(x => x.Claims), ReturnRate(back, sold),
                    rows.Select(x => x.Order).Distinct().Count(x => x.Amount > 0),
                    MoneyRounding.Round(rows.Sum(x => x.Line.PaidUnitPrice * x.Line.Active)), MoneyRounding.Round(rows.Sum(x => x.Line.KeptAmount)),
                    MoneyRounding.Round(rows.Sum(x => x.Line.Commission ?? 0m)), MoneyRounding.Round(rows.Where(x => x.Line.Commission is not null).Sum(x => x.Line.KeptAmount)), [], []);
            })
            .OrderBy(x => x.Known ? 0 : 1).ThenByDescending(x => x.SoldQuantity).ThenBy(x => x.Label, StringComparer.Ordinal)
            .ToList();

    internal static List<ReportProductView> Products(IReadOnlyList<OrderFact> orders, ReportCatalogNames names) =>
        orders.SelectMany(order => order.Lines)
            .GroupBy(line => line.Row.VariantId is { } variantId ? variantId.ToString("N") : $"sku:{line.Row.Sku}", StringComparer.Ordinal)
            .Select(group =>
            {
                var first = group.First().Row;
                var sold = group.Sum(x => x.Active);
                var back = group.Sum(x => x.Back);
                var title = group.Select(x => x.Row.Title).Where(x => !string.IsNullOrWhiteSpace(x)).GroupBy(x => x).OrderByDescending(x => x.Count()).Select(x => x.Key).FirstOrDefault() ?? first.Sku;
                return new ReportProductView(first.VariantId, first.ProductId, title, first.Sku,
                    first.BrandId is { } brandId && names.Brands.TryGetValue(brandId, out var brand) ? brand : Unknown,
                    first.CategoryId is { } categoryId && names.Categories.TryGetValue(categoryId, out var category) ? category : Unknown,
                    sold, back, ReturnRate(back, sold), MoneyRounding.Round(group.Sum(x => x.PaidUnitPrice * x.Active)),
                    MoneyRounding.Round(group.Sum(x => x.Commission ?? 0m)), MoneyRounding.Round(group.Where(x => x.Commission is not null).Sum(x => x.KeptAmount)),
                    NetAmount: MoneyRounding.Round(group.Sum(x => x.KeptAmount)));
            })
            .ToList();

    private static string ProductKey(ReportProductView product) => product.VariantId is { } variantId ? variantId.ToString("N") : $"sku:{product.Sku}";

    // Each product with its units sold in the previous period and its stock (where read); then the products that rose
    // most and those that fell most, a product sold only in the previous period falling to nothing.
    internal static (List<ReportProductView> Products, List<ReportProductView> Rising, List<ReportProductView> Falling) Movers(
        List<ReportProductView> products, List<ReportProductView> previousProducts, IReadOnlyDictionary<Guid, decimal> stock)
    {
        const int MoversCount = 10;
        decimal? Available(ReportProductView product) => product.VariantId is { } variantId && stock.TryGetValue(variantId, out var available) ? available : null;
        var before = previousProducts.ToDictionary(ProductKey, x => x.SoldQuantity, StringComparer.Ordinal);
        var current = products.Select(x => x with { PreviousSoldQuantity = before.GetValueOrDefault(ProductKey(x)), Available = Available(x) }).ToList();
        var byKey = current.ToDictionary(ProductKey, StringComparer.Ordinal);
        var rising = current.Where(x => x.SoldQuantity > x.PreviousSoldQuantity)
            .OrderByDescending(x => x.SoldQuantity - x.PreviousSoldQuantity).ThenBy(x => x.Title, StringComparer.Ordinal).Take(MoversCount).ToList();
        var falling = previousProducts
            .Select(x => byKey.TryGetValue(ProductKey(x), out var now) ? now
                : x with { SoldQuantity = 0m, ReturnedQuantity = 0m, ReturnRate = null, SalesAmount = 0m, EstimatedCommission = 0m, CommissionCoveredAmount = 0m, NetAmount = 0m, PreviousSoldQuantity = x.SoldQuantity, Available = Available(x) })
            .Where(x => x.PreviousSoldQuantity > x.SoldQuantity)
            .OrderByDescending(x => x.PreviousSoldQuantity - x.SoldQuantity).ThenBy(x => x.Title, StringComparer.Ordinal).Take(MoversCount).ToList();
        return (current, rising, falling);
    }

    private static List<ReportTimePointView> Series(IReadOnlyList<OrderFact> orders, IReadOnlyList<CancelledFact> cancelled, ReportPeriod period, string granularity)
    {
        var byBucket = orders.GroupBy(x => ReportBuckets.Start(x.Day, granularity)).ToDictionary(x => x.Key, x => x.ToList());
        var cancelledByBucket = cancelled.GroupBy(x => ReportBuckets.Start(x.Day, granularity)).ToDictionary(x => x.Key, x => x.Count());
        return ReportBuckets.Starts(period.From, period.To, granularity)
            .Select(start => byBucket.TryGetValue(start, out var rows)
                ? new ReportTimePointView(start, rows.Count, Sold(rows), Back(rows), rows.Sum(x => x.Kept), cancelledByBucket.GetValueOrDefault(start))
                : new ReportTimePointView(start, 0, 0m, 0m, 0m, cancelledByBucket.GetValueOrDefault(start)))
            .ToList();
    }

    private static ReportCancellationView Cancellations(IReadOnlyList<OrderFact> orders, IReadOnlyList<CancelledFact> cancelled)
    {
        decimal PartlyCancelled(IEnumerable<OrderFact> rows) => rows.SelectMany(x => x.Lines).Sum(x => Math.Max(0m, x.Row.CancelledQuantity));
        var platforms = orders.Select(x => x.PlatformCode).Concat(cancelled.Select(x => x.PlatformCode)).Distinct(StringComparer.Ordinal)
            .Select(code =>
            {
                var live = orders.Where(x => x.PlatformCode == code).ToList();
                var gone = cancelled.Where(x => x.PlatformCode == code).ToList();
                var goneUnits = gone.Sum(x => x.Quantity) + PartlyCancelled(live);
                return new ReportCancelGroupView(code, code, live.Count + gone.Count, gone.Count, goneUnits, Rate(goneUnits, live.SelectMany(x => x.Lines).Sum(x => x.Active) + goneUnits));
            })
            .OrderByDescending(x => x.CancelledOrders).ThenBy(x => x.Label, StringComparer.Ordinal)
            .ToList();
        var reasons = Reasons(cancelled.Select(x => Label(x.Reason, null))
            .Concat(orders.SelectMany(x => x.Lines).Where(x => x.Row.CancelledQuantity > 0).Select(x => Label(x.CancelReason, null))));
        // A partly cancelled line of a TRY order at its list price per unit, as a fully cancelled order is counted (the
        // line's own list price: Trendyol's lineGrossAmount, else the paid price plus the marketplace's discount).
        var partlyAmount = orders.Where(x => x.Currency == Try).SelectMany(x => x.Lines).Sum(x => PartlyListUnitPrice(x) * Math.Max(0m, x.Row.CancelledQuantity));
        var cancelledUnits = cancelled.Sum(x => x.Quantity) + PartlyCancelled(orders);
        return new(cancelled.Count, cancelledUnits, Rate(cancelledUnits, orders.SelectMany(x => x.Lines).Sum(x => x.Active) + cancelledUnits), CancelWarningRate, platforms, reasons,
            MoneyRounding.Round(cancelled.Sum(x => x.Amount) + partlyAmount));
    }

    // Durations come from the stored status times; both ends of a duration are stored the same way for a marketplace,
    // so the store's clock offset cancels out. A duration outside 0-60 days is taken for a bad record and left out.
    private static List<ReportCargoView> Cargo(IReadOnlyList<OrderFact> orders, IReadOnlyList<ReportPackageRow> packages)
    {
        var byOrder = orders.ToDictionary(x => x.Order.Id);
        var rows = packages.Where(x => x.Status != ShipmentPackageStatus.Cancelled && byOrder.ContainsKey(x.OrderId)).ToList();
        var total = rows.Count;
        static double? Hours(DateTimeOffset? from, DateTimeOffset? to) =>
            from is { } start && to is { } end && end >= start && end - start <= TimeSpan.FromDays(60) ? (end - start).TotalHours : null;
        return rows.GroupBy(x => ReportBuckets.CargoCompany(x.CargoProvider) ?? Unknown, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var ship = group.Select(x => Hours(byOrder[x.OrderId].Order.OrderedAt, x.ShippedAt)).Where(x => x is not null).Select(x => x!.Value).ToList();
                var deliver = group.Select(x => Hours(x.ShippedAt, x.DeliveredAt)).Where(x => x is not null).Select(x => x!.Value).ToList();
                var late = group.Where(x => x.ShippedAt is not null && byOrder[x.OrderId].Order.ShipmentDueAt is not null).ToList();
                var lateCount = late.Count(x => x.ShippedAt > byOrder[x.OrderId].Order.ShipmentDueAt);
                return new ReportCargoView(group.Key, group.Key != Unknown, group.Count(), total > 0 ? PercentRounding.Rate((decimal)group.Count() / total) : null,
                    ship.Count > 0 ? MeasureRounding.Round((decimal)ship.Average(), 1) : null, ship.Count,
                    deliver.Count > 0 ? MeasureRounding.Round((decimal)deliver.Average(), 1) : null, deliver.Count,
                    lateCount, late.Count, late.Count > 0 ? PercentRounding.Rate((decimal)lateCount / late.Count) : null);
            })
            .OrderBy(x => x.Known ? 0 : 1).ThenByDescending(x => x.Packages).ThenBy(x => x.Label, StringComparer.Ordinal)
            .ToList();
    }

    // Orders by weekday (Monday first) and hour of the tenant's local order time.
    private static List<IReadOnlyList<int>> Heatmap(IReadOnlyList<OrderFact> orders, TimeZoneInfo timezone)
    {
        var grid = Enumerable.Range(0, 7).Select(_ => new int[24]).ToArray();
        foreach (var order in orders)
        {
            var local = TimeZoneInfo.ConvertTime(order.Order.RealAt, timezone);
            grid[((int)local.DayOfWeek + 6) % 7][local.Hour]++;
        }
        return grid.Select(row => (IReadOnlyList<int>)row).ToList();
    }

    private static ReportCustomerView Customers(IReadOnlyList<OrderFact> orders)
    {
        var identified = orders.Where(x => !string.IsNullOrEmpty(x.CustomerKey)).ToList();
        var byCustomer = identified.GroupBy(x => x.CustomerKey!, StringComparer.Ordinal).Select(x => x.Count()).ToList();
        var repeat = byCustomer.Count(x => x > 1);
        return new(identified.Count, orders.Count - identified.Count, byCustomer.Count, repeat,
            byCustomer.Count > 0 ? PercentRounding.Rate((decimal)repeat / byCustomer.Count) : null,
            byCustomer.Count > 0 ? MeasureRounding.Round((decimal)identified.Count / byCustomer.Count, 2) : null);
    }

    // A status set by hand decides; then an issued panel invoice; then the marketplace's own word; else unknown.
    internal static string InvoiceBucket(ReportPackageRow package) =>
        package.ManualInvoiceStatus?.Trim().ToUpperInvariant() switch
        {
            "UPLOADED" => "INVOICED",
            "PENDING" => "NOT_INVOICED",
            _ => package.PanelInvoiced || package.MarketplaceInvoiceStatus is MarketplaceInvoiceStatus.Invoiced or MarketplaceInvoiceStatus.Received ? "INVOICED"
                : package.MarketplaceInvoiceStatus is MarketplaceInvoiceStatus.NotInvoiced or MarketplaceInvoiceStatus.Rejected ? "NOT_INVOICED"
                : "UNKNOWN"
        };

    // A package's amount for the invoice buckets: its own when stored; one stored without (Hepsiburada's status lists
    // carry no amount) is the order's whole total when it is the order's only live package, else its lines' value,
    // else an even share of what the priced packages leave of the order total.
    internal static decimal PackageAmount(ReportPackageRow package)
    {
        if (package.Amount > 0m) return package.Amount;
        if (package.LivePackages <= 1) return Math.Max(0m, package.OrderAmount);
        if (package.AllocatedAmount > 0m) return package.AllocatedAmount;
        return package.UnpricedPackages > 0 ? Math.Max(0m, package.OrderAmount - package.PricedSiblingsAmount) / package.UnpricedPackages : 0m;
    }

    internal static decimal PartlyListUnitPrice(LineFact line) => line.ListUnitPrice > 0m ? line.ListUnitPrice : line.Row.UnitPrice + line.Row.PlatformDiscount;

    internal const string ReturnedInvoiceLabel = "İade – Fatura Gerekmez";

    // A package not invoiced whose package came back (Returned) or whose order came back in full needs no invoice (the
    // invoice page's "İade edildi, fatura kesilmez", InvoiceSaleReturnPolicy): its own bucket, not "Faturasız". A
    // partly returned order is still invoiced for its kept units; an invoice already issued stays Faturalı.
    internal static string ReportedInvoiceBucket(ReportPackageRow package, OrderFact order)
    {
        var bucket = InvoiceBucket(package);
        if (bucket != "NOT_INVOICED") return bucket;
        var fullyReturned = order.Lines.Any(x => x.Active > 0) && order.Lines.Where(x => x.Active > 0).All(x => x.Back >= x.Active);
        if (package.Status == ShipmentPackageStatus.Returned || fullyReturned) return "RETURNED";
        // The marketplace's refusal stays "Faturasız" (InvoiceLabelPolicy.ForTracking keeps that label too).
        return package.OutsidePanel && (package.MarketplaceInvoiceStatus != MarketplaceInvoiceStatus.Rejected || InvoiceLabelPolicy.ManualInvoiceLabel(package.ManualInvoiceStatus) is not null)
            ? OutsidePanelBucket : bucket;
    }

    // Uninvoiced packages of the stores whose "Fatura Takibi" is off: no warning, and in the report only when there are any.
    internal const string OutsidePanelBucket = "OUTSIDE_PANEL";

    private static ReportInvoiceView Invoices(IReadOnlyList<OrderFact> orders, IReadOnlyList<ReportPackageRow> packages)
    {
        var byOrder = orders.ToDictionary(x => x.Order.Id);
        var rows = packages.Where(x => x.Status != ShipmentPackageStatus.Cancelled && byOrder.ContainsKey(x.OrderId))
            .Select(x => (Package: x, Order: byOrder[x.OrderId], Bucket: ReportedInvoiceBucket(x, byOrder[x.OrderId]))).ToList();
        var labels = new[] { ("INVOICED", "Faturalı"), ("NOT_INVOICED", "Faturasız"), ("RETURNED", ReturnedInvoiceLabel), ("UNKNOWN", Unknown) }.ToList();
        if (rows.Any(x => x.Bucket == OutsidePanelBucket)) labels.Insert(2, (OutsidePanelBucket, "Fatura Panel Dışında"));
        var buckets = labels.Select(item => new ReportInvoiceBucketView(item.Item1, item.Item2, rows.Count(x => x.Bucket == item.Item1),
            MoneyRounding.Round(rows.Where(x => x.Bucket == item.Item1 && x.Order.Currency == Try).Sum(x => x.Package.Amount)))).ToList();
        var platforms = rows.GroupBy(x => x.Order.PlatformCode, StringComparer.Ordinal)
            .Select(group => new ReportInvoicePlatformView(group.Key, group.Count(x => x.Bucket == "INVOICED"), group.Count(x => x.Bucket == "NOT_INVOICED"), group.Count(x => x.Bucket == "UNKNOWN"), group.Count(x => x.Bucket == "RETURNED"), group.Count(x => x.Bucket == OutsidePanelBucket)))
            .OrderByDescending(x => x.Invoiced + x.NotInvoiced + x.Unknown + x.Returned + x.OutsidePanel).ToList();
        return new(buckets, platforms);
    }

    private static ReportStockView StockView(IReadOnlyList<ReportProductView> products, IReadOnlyDictionary<Guid, decimal> stock, int days)
    {
        ReportStockRowView Row(ReportProductView product)
        {
            var kept = product.SoldQuantity - product.ReturnedQuantity;
            var daily = days > 0 ? MeasureRounding.Round(kept / days, 2) : (decimal?)null;
            decimal? available = product.VariantId is { } variantId && stock.TryGetValue(variantId, out var value) ? value : null;
            return new(product.VariantId, product.Title, product.Sku, kept, available, daily,
                available is { } onHand && daily is > 0 ? MeasureRounding.Round(Math.Max(0m, onHand) / daily.Value, 1) : null);
        }
        var sellers = products.Where(x => x.VariantId != null && x.SoldQuantity - x.ReturnedQuantity > 0)
            .OrderByDescending(x => x.SoldQuantity - x.ReturnedQuantity).ThenBy(x => x.Title, StringComparer.Ordinal).ToList();
        return new(days, sellers.Take(TopCount).Select(Row).ToList(),
            sellers.Select(Row).Where(x => x.Available is <= 0).Take(TopCount * 2).ToList());
    }

    private static List<ReportReasonView> Reasons(IEnumerable<string> labels) =>
        labels.GroupBy(x => x, StringComparer.Ordinal)
            .Select(group => new ReportReasonView(group.Key, group.Key != Unknown, group.Count()))
            .OrderBy(x => x.Known ? 0 : 1).ThenByDescending(x => x.Count).ThenBy(x => x.Reason, StringComparer.Ordinal)
            .ToList();

    // The same reason under one name: the marketplace's text when it gave one, else its code, else "Bilinmiyor".
    // A return's reason as the marketplace's own option, never the customer's note: Trendyol keeps the customer's note
    // in the text when there is one, so its reason is read from the option's code (BIGSIZE, DISLIKE…); Hepsiburada and
    // n11 send the option's name as the code. Only a claim with no code falls back to its text.
    internal static string ClaimReason(string? platformCode, string? code, string? text)
    {
        var key = code?.Trim();
        if (string.IsNullOrEmpty(key)) return Label(text, null);
        if (string.Equals(platformCode, PlatformCodes.Trendyol, StringComparison.OrdinalIgnoreCase))
            return TrendyolClaimReasons.GetValueOrDefault(key.ToUpperInvariant()) ?? Label(null, key);
        return Label(key, null);
    }

    // Trendyol's return reason options by code. The first six are Trendyol's own names (the text of the live claims
    // with no customer note, 24 Oct 2026); the rest, rare, are named after their code.
    private static readonly Dictionary<string, string> TrendyolClaimReasons = new(StringComparer.Ordinal)
    {
        ["BIGSIZE"] = "Bedeni/Ebatı Büyük Geldi",
        ["SMALLSIZE"] = "Bedeni/Ebatı Küçük Geldi",
        ["DISLIKE"] = "Beğenmedim",
        ["ABANDON"] = "Vazgeçtim",
        ["UNDELIVERED"] = "Teslim edilemeyen gönderi",
        ["WRONGORDER"] = "Yanlış sipariş verdim",
        ["UNDELIVEREDINT"] = "Teslim edilemeyen yurt dışı gönderi",
        ["WRONGITEM"] = "Yanlış ürün gönderildi",
        ["DAMAGEDITEM"] = "Hasarlı ürün gönderildi",
        ["FAKEPRODUCT"] = "Ürün orijinal değil",
        ["LATEINTDELIVERY"] = "Yurt dışı teslimat gecikti",
        ["OTHER"] = "Diğer",
        // As Trendyol's seller panel names it (1000000001, owner's screenshot 18 Nov 2026): an exchange request.
        ["WRONGCHANGEREQUEST"] = "Yanlış gelen ürünümü değiştirmek istiyorum"
    };

    internal static string Label(string? text, string? code)
    {
        var label = !string.IsNullOrWhiteSpace(text) ? text.Trim() : !string.IsNullOrWhiteSpace(code) ? code.Trim() : Unknown;
        return label.Length > 120 ? label[..120] : label;
    }

    private static string Fold(string? district) => district is null ? Unknown : district.ToUpper(CultureInfo.GetCultureInfo("tr-TR"));

    private const string UnknownCountryVat = "Satış KDV'si Türkiye'deki gibi sayıldı, Net KDV tahminidir.";

    private static List<string> Notes(ReportSummaryView summary, ReportCommissionView commission, ReportCostView cost, IReadOnlyList<OrderFact> orders,
        IReadOnlyList<CancelledFact> cancelled, ReportInput input)
    {
        var tr = CultureInfo.GetCultureInfo("tr-TR");
        string Count(int value) => value.ToString("N0", tr);
        string Percent(decimal? value) => ReportPercent.Of(value ?? 0m);
        var notes = new List<string>
        {
            "Satış tutarı liste fiyatından satıcı indirimi düşülmüş tutardır; pazaryerinin kendi indirimi (Trendyol indirimi gibi) satıcıya ödendiği için dahildir (iptal edilen paketler hariç); net ciro iade edilenler düşülerek Genel Bakış ile aynı kuralla hesaplanır.",
            "İadeler ve iptaller siparişin verildiği döneme yazılır; iade talebi sayısına reddedilen ve iptal edilen talepler girmez."
        };
        if (summary.OrdersWithoutAmount > 0)
        {
            var platforms = orders.Where(x => x.Amount <= 0 && x.Currency == Try).GroupBy(x => x.PlatformCode).OrderByDescending(x => x.Count())
                .Select(x => $"{x.Key} {Count(x.Count())}");
            notes.Add($"{Count(summary.OrdersWithoutAmount)} siparişte tutar yok ({string.Join(", ", platforms)}); adetlerde sayılır, tutarlarda 0 ₺ değil \"tutar yok\" olarak okunmalıdır."
                + (orders.Any(x => x.PlatformCode == PlatformCodes.Shopify && x.Amount <= 0) ? " Shopify siparişlerinde tutar gelmiyor." : ""));
        }
        if (summary.OrdersWithoutCity > 0)
        {
            var platforms = orders.Where(x => x.City is null && x.Country == ReportBuckets.Turkey).GroupBy(x => x.PlatformCode).OrderByDescending(x => x.Count())
                .Select(x => $"{x.Key} {Count(x.Count())}");
            notes.Add($"{Count(summary.OrdersWithoutCity)} siparişin adresinde il okunamadı ({string.Join(", ", platforms)}); şehir tablosunda \"Bilinmiyor\" altında.");
        }
        if (orders.Where(x => ReportBuckets.Abroad(x.Country)).GroupBy(x => x.Country).OrderByDescending(x => x.Count()).Select(x => $"{ReportBuckets.CountryName(x.Key)} {Count(x.Count())}").ToList() is { Count: > 0 } abroad)
            notes.Add($"{Count(orders.Count(x => ReportBuckets.Abroad(x.Country)))} sipariş yurt dışına gitti ({string.Join(", ", abroad)}); Trendyol yurt dışı vitrin siparişlerinin adresi İstanbul'daki ihracat deposu olduğundan il dağılımına girmez, Dünya haritasında ülkesinde gösterilir.");
        if (orders.Count(x => x.Country == ReportBuckets.UnknownCountry && input.OrderExtras.GetValueOrDefault(x.Order.Id)?.ClaimBuilt == true) is var unknownCountry and > 0)
            notes.Add($"{Count(unknownCountry)} Trendyol siparişi iade kaydından kuruldu ve vitrini henüz okunamadı; ülkesi bilinmediği için il dağılımına ve yurt dışı siparişlere girmez, ülke tablosunda \"Bilinmiyor\" altında. {UnknownCountryVat}");
        if (orders.Where(x => x.Country == ReportBuckets.UnknownCountry && input.OrderExtras.GetValueOrDefault(x.Order.Id)?.ClaimBuilt != true).ToList() is { Count: > 0 } unnamed)
            notes.Add($"{Count(unnamed.Count)} siparişin ülkesi okunamadı ({string.Join(", ", unnamed.Select(x => x.PlatformCode).Distinct())}); ülke tablosunda \"Bilinmiyor\" altında. {UnknownCountryVat}");
        if (orders.Where(x => x.Order.UnreadableLines > 0).GroupBy(x => x.PlatformCode).OrderByDescending(x => x.Count())
                .Select(x => $"{x.Key} {Count(x.Count())}").ToList() is { Count: > 0 } unreadable)
            notes.Add($"{Count(orders.Count(x => x.Order.UnreadableLines > 0))} siparişte okunamayan ürün satırı var ({string.Join(", ", unreadable)}); "
                + "bu siparişlerin ürün adetleri ve kârı eksik (kârı hesaplanmaz), tutarı pazaryerinin sipariş toplamından gelir; PttAVM toplam göndermediği için orada tutar da eksik olabilir. Siparişler yeniden okunuyor.");
        if (summary.OtherCurrencyOrders > 0)
            notes.Add($"{Count(summary.OtherCurrencyOrders)} sipariş TRY dışında bir para biriminde; tutarlara girmez, yalnız adetlerde sayılır.");
        notes.Add(commission.CoveredRevenue <= 0
            ? "Komisyon bilgisi olan satış yok; tahmini komisyon ve hakediş hesaplanamaz."
            : $"Komisyon, Hepsiburada, N11 ve Pazarama siparişlerinde pazaryerinin finans kaydı varsa oradaki gerçek tutardır (iadeler ve düzeltmeler düşülmüş); diğer siparişlerde siparişte gelen komisyon oranı ya da tutarı üzerinden, iade edilmeyen adetler için tahmin edilir. Hakediş kesinleşmiş değildir. Komisyon bilgisi net cironun {Percent(commission.Coverage)} kadarında var; Shopify komisyon göndermez, Pazarama yalnız finans hareketinde gönderir, N11 oranları tutarsız olabilir.{OwnStoreCostTexts.CommissionNote(input, orders)}");
        notes.AddRange(ReportCostNotes.Of(cost));
        notes.Add("Kargo süreleri pazaryerinin bildirdiği durum zamanlarından hesaplanır (yaklaşık); zamanı olmayan paketler süre ortalamasına girmez.");
        notes.Add("Müşteri sayısı mağazanın müşteri numarası, e-posta ya da telefondan üretilen tek yönlü bir anahtarla sayılır; aynı kişi iki pazaryerinde iki müşteri sayılabilir.");
        if (cancelled.Count > 0)
            notes.Add($"{Count(cancelled.Count)} iptal edilen sipariş satışa ve adetlere girmez; İptaller sekmesinde gösterilir.");
        if (input.IncludesTest) notes.Add("Test ortamı mağazalarının siparişleri dahil.");
        return notes;
    }

    private static decimal Sold(IEnumerable<OrderFact> rows) => rows.Sum(x => x.Lines.Sum(line => line.Active));
    private static decimal Back(IEnumerable<OrderFact> rows) => rows.Sum(x => x.Lines.Sum(line => line.Back));
    private static decimal? Rate(decimal part, decimal whole) => whole > 0 ? PercentRounding.Rate(part / whole) : null;

    // İade Oranı, the one formula of the report (summary, platform, store, city, brand, category, product; scan C-9):
    // units returned ÷ units sold, the cancelled units left out (a cancelled unit never reached the buyer and cannot come
    // back). It is the only basis every row can be computed on: a wholly cancelled order has no city or brand lines.
    internal static decimal? ReturnRate(decimal returnedUnits, decimal soldUnits) => Rate(returnedUnits, soldUnits);

    // TypedCommission: the commission is the shop's typed rate's (OwnStoreCosts), as the line carried none.
    internal sealed record LineFact(ReportLineRow Row, decimal Active, decimal Back, decimal PaidUnitPrice, decimal? Commission, string? CancelReason, decimal ListUnitPrice = 0m,
        bool TypedCommission = false)
    {
        public decimal KeptUnits => Active - Back;
        public decimal KeptAmount => PaidUnitPrice * KeptUnits;
    }

    // Country: where the order goes (ReportBuckets.Country); City and District are only set for an order to Turkey.
    // RealCommission: the lines carry the commission the marketplace's own finance records charged (Hepsiburada, n11,
    // Pazarama; ReportMarketplaceCommissions), and EstimatedCommission is what the estimate said for them (null: none).
    internal sealed record OrderFact(ReportOrderRow Order, string PlatformCode, string Currency, DateOnly Day, string? City, string? District, string? CustomerKey,
        decimal Amount, decimal Back, decimal Kept, List<LineFact> Lines, int Claims, string Country = ReportBuckets.Turkey, decimal BackList = 0m,
        bool RealCommission = false, decimal? EstimatedCommission = null, IReadOnlyList<TrendyolSameDay>? FeePackages = null)
    {
        // Each sale package's standing to Trendyol's platform service fee (TrendyolPlatformFee); one plain package when not told.
        // A return of it was accepted in the last 30 days and no record of this marketplace gives its commission back yet; for Trendyol the
        // statement is asked where it is read (ReportCosts, ReportOrderProfit).
        public bool RefundAwaited { get; init; }

        // The lines carry the recorded commission of a Hepsiburada, n11 or Pazarama order less the part such a return will give back.
        public bool RecordedRefundAwaited { get; init; }

        public IReadOnlyList<TrendyolSameDay> PackageFees => FeePackages ?? [TrendyolSameDay.Unmarked];
    }

    internal sealed record CancelledFact(ReportOrderRow Order, string PlatformCode, DateOnly Day, decimal Quantity, string? Reason, decimal Amount = 0m);
}
