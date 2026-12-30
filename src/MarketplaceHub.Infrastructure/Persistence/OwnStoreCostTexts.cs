using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// The reports' sentences about the figures a shop typed for its store (OwnStoreCosts): a text that says where a cost comes from names
// the figure really used. Nothing typed adds nothing to any text.
internal static class OwnStoreCostTexts
{
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    public const string TypedCargo = "Mağazanın girdiği kargo tutarından";
    public const string TypedFee = "Mağazanın girdiği hizmet bedelinden";

    public static string Amount(decimal value) => $"{value.ToString("N2", Turkish)} ₺";
    private static string Percent(decimal value) => $"%{value.ToString("0.##", Turkish)}";

    // Where an order's estimated commission comes from when a line of it took the typed rate; null when none did.
    public static string? Commission(IReadOnlyList<ReportBuilder.LineFact> lines, OwnStoreCosts own)
    {
        if (own.CommissionRate is not { } rate || !lines.Any(line => line.TypedCommission)) return null;
        return lines.All(line => line.TypedCommission) ? $"Mağazanın girdiği komisyon oranından ({Percent(rate)})"
            : $"Siparişteki komisyon oranından; oranı gelmeyen üründe mağazanın girdiği orandan ({Percent(rate)})";
    }

    // Where a Trendyol order's estimated cargo comes from.
    public static string TrendyolCargo(OwnStoreCosts own, decimal? learned) =>
        own.Cargo is not null ? $"{TypedCargo}; fatura kesilince kesin tutar yansır"
        : learned is not null ? "Mağazanın güncel kargo tarifesinden; fatura kesilince kesin tutar yansır"
        : $"Mağazaya henüz kargo faturası gelmedi; başlangıç tutarı {Amount(OwnStoreCosts.StartingTrendyolCargo)} sayıldı, fatura kesilince kesin tutar yansır";

    // What a Trendyol order's typed service fee counted.
    public static string TrendyolFee(decimal fee, int packages, bool abroad) =>
        (packages == 1 ? $"Mağazanın girdiği tutar: {Amount(fee)}" : $"{packages} paket, paket başına mağazanın girdiği tutar: {Amount(fee)}") + (abroad ? " ve satışın %6'sı" : "");

    // How the report's note says the Trendyol cargo not billed yet was estimated, over the stores that wait for a cargo invoice in the
    // period and have an amount: typed, learned or the starting one. average, sampleOrders: the report's own cargo tariff.
    public static string TrendyolCargoBasis(ReportInput input, IReadOnlyList<Guid> waiting, decimal? average, int sampleOrders)
    {
        string Tariff(decimal usual, int orders) => $"mağazanın güncel kargo tarifesiyle ({Amount(usual)}: dönem sonundan önceki 30 günün, o günlerde kargo faturası yoksa 60 günün "
            + $"{orders.ToString("N0", Turkish)} faturalı siparişinde en sık kesilen tutar)";
        var typed = waiting.Select(store => input.Own(store).Cargo).OfType<decimal>().Distinct().Order().ToList();
        var untyped = waiting.Where(store => input.Own(store).Cargo is null).ToList();
        var samples = untyped.Select(store => input.Finance?.CargoSamples.GetValueOrDefault(store)).OfType<ReportCargoSample>().Where(sample => sample.Orders > 0).ToList();
        var starts = untyped.Any(store => input.Finance?.CargoSamples.GetValueOrDefault(store)?.PerOrder is null);
        // Nothing but tariffs: the report's own average.
        if (typed.Count == 0 && !starts && average is { } usualOfAll) return Tariff(usualOfAll, sampleOrders);
        var billed = samples.Sum(sample => sample.Orders);
        var parts = new List<string>();
        if (billed > 0) parts.Add(Tariff(MoneyRounding.Round(samples.Sum(sample => sample.Amount) / billed), billed));
        if (typed.Count > 0) parts.Add($"mağazanın girdiği kargo tutarıyla ({string.Join(", ", typed.Select(Amount))})");
        if (starts) parts.Add($"{Amount(OwnStoreCosts.StartingTrendyolCargo)} başlangıç tutarıyla (mağazaya henüz kargo faturası gelmedi)");
        return string.Join(" ve ", parts);
    }

    // Added to the other marketplaces' cost note.
    public static string Platforms(ReportInput input)
    {
        var stores = Typed(input, store => store.Costs.Cargo is not null || store.Costs.TypedFee || !store.Costs.PaysReturn);
        return stores.Count == 0 ? "" : $" Kendi tutarı girilen mağazalarda ({string.Join(", ", stores)}) tarifenin yerine mağazanın girdiği tutarlar kullanıldı.";
    }

    // Added to the commission's note.
    public static string CommissionNote(ReportInput input, IReadOnlyList<ReportBuilder.OrderFact> orders)
    {
        var used = orders.Where(order => order.Lines.Any(line => line.TypedCommission)).Select(order => order.Order.ConnectionId).ToHashSet();
        var stores = used.Where(store => input.Own(store).CommissionRate is not null && input.Channels.ContainsKey(store))
            .Select(store => $"{input.Channels[store].DisplayName} {Percent(input.Own(store).CommissionRate!.Value)}").Order(StringComparer.Ordinal).ToList();
        return stores.Count == 0 ? "" : $" Siparişinde oranı gelmeyen satışlarda mağazanın girdiği komisyon oranı kullanıldı ({string.Join(", ", stores)}).";
    }

    private static List<string> Typed(ReportInput input, Func<(ReportChannelView Channel, OwnStoreCosts Costs), bool> uses)
    {
        var sold = input.Orders.Select(order => order.ConnectionId).ToHashSet();
        return input.Channels.Values.Where(channel => sold.Contains(channel.Id) && ReportPlatformCosts.Covers(channel.PlatformCode)).Select(channel => (Channel: channel, Costs: input.Own(channel.Id)))
            .Where(uses).Select(store => store.Channel.DisplayName).Order(StringComparer.Ordinal).ToList();
    }
}
