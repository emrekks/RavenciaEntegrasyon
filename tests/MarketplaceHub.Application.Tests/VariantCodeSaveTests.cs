using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// O7/D6: the codes a save leaves on the family's rows, checked together before anything is written.
public sealed class VariantCodeSaveTests
{
    [Fact]
    public void A_code_on_an_updated_and_a_new_row_is_named_with_both_rows()
    {
        var duplicates = VariantCodeAvailability.DuplicatesInSave([
            new("variant:a", "MZ071-M", "8690000000011"),
            new("variant:b", "MZ071-L", null),
            new("new:0", " mz071-m ", "8690000000011")
        ]);

        Assert.Equal(2, duplicates.Count);
        Assert.Equal(("sku", "MZ071-M"), (duplicates[0].Field, duplicates[0].Code));
        Assert.Equal(["new:0", "variant:a"], duplicates[0].RowRefs);
        Assert.Equal("barcode", duplicates[1].Field);

        var (message, fields) = VariantCodeAvailability.DescribeDuplicates(duplicates);
        Assert.Contains("MZ071-M iki varyantta kullanılıyor", message);
        Assert.Contains("hiçbir değişiklik kaydedilmedi", message);
        Assert.Equal("sku\tMZ071-M\t\tSAME_SAVE\tnew:0,variant:a", fields["variantCodeConflicts"][0]);
    }

    // The family's rows are read without an ORDER BY, so their order differs between runs; the answer must not.
    [Fact]
    public void The_duplicates_and_their_rows_are_listed_in_the_same_order_whatever_order_the_rows_arrive_in()
    {
        VariantCodeAvailability.SaveRow[] rows =
        [
            new("variant:c", "B-2", "8690000000022"),
            new("variant:a", "A-1", "8690000000011"),
            new("new:1", "b-2", "8690000000011"),
            new("variant:b", "A-1", null),
            new("new:0", "B-2", "8690000000022")
        ];
        var expected = VariantCodeAvailability.DuplicatesInSave(rows);
        Assert.Equal(["sku", "sku", "barcode", "barcode"], expected.Select(x => x.Field));
        Assert.Equal(["A-1", "B-2", "8690000000011", "8690000000022"], expected.Select(x => x.Code));
        Assert.Equal(["variant:a", "variant:b"], expected[0].RowRefs);
        Assert.Equal(["new:0", "new:1", "variant:c"], expected[1].RowRefs);

        var describedExpected = VariantCodeAvailability.DescribeDuplicates(expected);
        foreach (var order in new[] { rows.Reverse(), rows.OrderBy(x => x.RowRef, StringComparer.Ordinal), rows.Skip(2).Concat(rows.Take(2)) })
        {
            var duplicates = VariantCodeAvailability.DuplicatesInSave([.. order]);
            Assert.Equal(expected.Select(x => (x.Field, x.Code, string.Join(',', x.RowRefs))), duplicates.Select(x => (x.Field, x.Code, string.Join(',', x.RowRefs))));
            var described = VariantCodeAvailability.DescribeDuplicates(duplicates);
            Assert.Equal(describedExpected.Message, described.Message);
            Assert.Equal(describedExpected.Fields["variantCodeConflicts"], described.Fields["variantCodeConflicts"]);
        }
    }

    [Fact]
    public void Blank_codes_and_distinct_codes_are_no_clash()
    {
        Assert.Empty(VariantCodeAvailability.DuplicatesInSave([
            new("variant:a", "A-1", null),
            new("variant:b", "A-2", ""),
            new("new:0", "A-3", "  ")
        ]));
    }
}
