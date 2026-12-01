using System.Globalization;
using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// The result list grouped by model and colour (MarketplaceComparisonGroups), and the same order for the Excel file.
// Counts and stock totals cover every row of a group; the rows shown are those the filter keeps. A group "has a difference"
// when a row needs the owner: a stock difference (sent or skipped by the send), a linked variant the marketplace lacks, or
// a listing the panel does not know that holds stock. Those groups come first; inside, colours and sizes in order.
public static class MarketplaceComparisonGrouping
{
    public static MarketplaceComparisonGroups Group(IReadOnlyList<MarketplaceComparisonRowView> all, Func<MarketplaceComparisonRowView, bool> shown, bool truncated)
    {
        var panelRows = all.Where(row => row.Outcome != MarketplaceComparisonOutcomes.Unmatched).ToList();
        var unmatchedRows = all.Where(row => row.Outcome == MarketplaceComparisonOutcomes.Unmatched).ToList();
        var models = Models(panelRows, row => row.ModelId is { } model ? $"m:{model:N}" : row.ModelCode is { } code ? $"c:{code}" : $"v:{row.VariantId:N}", shown);
        var unmatched = Models(unmatchedRows, row => row.ModelCode is { } code ? $"c:{code}" : $"x:{row.ExternalCode}", shown);
        return new(models, unmatched, models.Sum(model => model.Colours.Sum(colour => colour.Rows.Count)) + unmatched.Sum(model => model.Colours.Sum(colour => colour.Rows.Count)), truncated);
    }

    // Every row in the order the groups give (the Excel file).
    public static IEnumerable<MarketplaceComparisonRowView> Ordered(MarketplaceComparisonGroups groups) =>
        groups.Unmatched.Where(model => model.HasDifference).Concat(groups.Models).Concat(groups.Unmatched.Where(model => !model.HasDifference))
            .SelectMany(model => model.Colours.SelectMany(colour => colour.Rows));

    public static bool NeedsOwner(MarketplaceComparisonRowView row) =>
        row.Outcome is MarketplaceComparisonOutcomes.Different or MarketplaceComparisonOutcomes.Skipped or MarketplaceComparisonOutcomes.Missing
        || row.Direction == MarketplaceComparisonDirections.MarketplaceOnSale;

    private static List<MarketplaceComparisonModelGroup> Models(IReadOnlyList<MarketplaceComparisonRowView> rows, Func<MarketplaceComparisonRowView, string> key, Func<MarketplaceComparisonRowView, bool> shown) =>
        rows.GroupBy(key)
            .Select(model =>
            {
                var colours = model.GroupBy(row => row.ProductId is { } card && row.Outcome != MarketplaceComparisonOutcomes.Unmatched ? $"p:{card:N}" : $"r:{row.Colour}")
                    .Select(colour =>
                    {
                        var list = colour.ToList();
                        var visible = list.Where(shown).OrderBy(row => SizeOrder(row.Size)).ThenBy(row => row.Size, StringComparer.CurrentCulture).ThenBy(row => row.Sku, StringComparer.Ordinal)
                            .ThenBy(row => row.Outcome == MarketplaceComparisonOutcomes.SecondListing ? 1 : 0).ToList();
                        return new MarketplaceComparisonColourGroup(colour.Key, list.Select(row => row.Colour).FirstOrDefault(value => value is not null), list.Select(row => row.Title).FirstOrDefault(value => value is not null),
                            Counts(list), PanelTotal(list), MarketplaceTotal(list), list.Any(NeedsOwner), visible);
                    })
                    .OrderByDescending(colour => colour.HasDifference).ThenBy(colour => colour.Colour ?? colour.Title, StringComparer.CurrentCulture)
                    .ToList();
                var first = model.First();
                var all = model.ToList();
                return new MarketplaceComparisonModelGroup(model.Key, first.ModelCode, all.Select(row => row.Brand).FirstOrDefault(value => value is not null), Counts(all), PanelTotal(all), MarketplaceTotal(all),
                    colours.Any(colour => colour.HasDifference), colours.Where(colour => colour.Rows.Count > 0).ToList());
            })
            .Where(model => model.Colours.Count > 0)
            .OrderByDescending(model => model.HasDifference)
            .ThenByDescending(model => model.Counts.OnSale + model.Counts.Different + model.Counts.Skipped)
            .ThenBy(model => model.ModelCode ?? "￿", StringComparer.Ordinal)
            // A stable order for groups without a model code: the first stock code they list, then the key.
            .ThenBy(model => model.Colours.SelectMany(colour => colour.Rows).Select(row => row.Sku).FirstOrDefault() ?? "￿", StringComparer.Ordinal)
            .ThenBy(model => model.Key, StringComparer.Ordinal)
            .ToList();

    private static MarketplaceComparisonCounts Counts(IReadOnlyCollection<MarketplaceComparisonRowView> rows)
    {
        int Count(string outcome) => rows.Count(row => row.Outcome == outcome);
        return new(Count(MarketplaceComparisonOutcomes.Same), Count(MarketplaceComparisonOutcomes.Different), Count(MarketplaceComparisonOutcomes.Skipped), Count(MarketplaceComparisonOutcomes.Unreadable),
            Count(MarketplaceComparisonOutcomes.PassiveOffer), Count(MarketplaceComparisonOutcomes.SecondListing), Count(MarketplaceComparisonOutcomes.Unmatched), Count(MarketplaceComparisonOutcomes.Missing),
            rows.Count(row => row.Direction == MarketplaceComparisonDirections.MarketplaceOnSale), Count(MarketplaceComparisonOutcomes.NotApproved));
    }

    // The stock totals of the compared listings only (one per variant): a second listing or an unknown value adds nothing.
    private static decimal PanelTotal(IEnumerable<MarketplaceComparisonRowView> rows) =>
        rows.Where(row => row.Field == MarketplaceComparisonFields.Stock && row.Outcome is MarketplaceComparisonOutcomes.Same or MarketplaceComparisonOutcomes.Different or MarketplaceComparisonOutcomes.Skipped)
            .Sum(row => Number(row.PanelValue));

    private static decimal MarketplaceTotal(IEnumerable<MarketplaceComparisonRowView> rows) =>
        rows.Where(row => row.Field == MarketplaceComparisonFields.Stock && row.Outcome is MarketplaceComparisonOutcomes.Same or MarketplaceComparisonOutcomes.Different or MarketplaceComparisonOutcomes.Skipped
                || row.Outcome == MarketplaceComparisonOutcomes.Unmatched)
            .Sum(row => Number(row.MarketplaceValue));

    private static decimal Number(string? value) => decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var number) ? number : 0m;

    // Clothing sizes in their natural order; numbers by value; anything else after them.
    private static readonly string[] Sizes = ["XXS", "XS", "S", "M", "L", "XL", "XXL", "2XL", "XXXL", "3XL", "4XL", "5XL"];

    private static int SizeOrder(string? size)
    {
        if (string.IsNullOrWhiteSpace(size)) return 0;
        var index = Array.IndexOf(Sizes, size.Trim().ToUpperInvariant());
        if (index >= 0) return 100 + index;
        return int.TryParse(size.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? 1000 + Math.Clamp(number, 0, 100_000) : 200_000;
    }
}
