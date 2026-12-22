using System.Globalization;
using System.Text;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Imports;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class ShopifyOrderCsvParserTests
{
    [Fact]
    public void Parse_GroupsShopifyLineRowsAndReadsOrderTotalsOnlyOnce()
    {
        var headers = new[]
        {
            "Name", "Created at", "Email", "Currency", "Subtotal", "Shipping", "Taxes", "Total", "Discount Amount",
            "Lineitem name", "Lineitem quantity", "Lineitem price", "Lineitem sku", "Billing Name",
            "Billing Address1", "Billing City", "Shipping Name", "Shipping Address1", "Shipping City"
        };
        var first = Row(headers.Length, (0, "#R1013"), (1, "2026-07-07 21:42:00 +0300"), (2, "buyer@example.test"), (3, "TRY"), (4, "120.00"), (5, "0.00"),
            (6, "20.00"), (7, "140.00"), (8, "10.00"), (9, "Blue dress, small"), (10, "2"), (11, "60.00"),
            (12, "SKU-1"), (13, "Ada Example"), (14, "Street, building 2"), (15, "Istanbul"), (16, "Ada Example"),
            (17, "Street, building 2"), (18, "Istanbul"));
        var second = Row(headers.Length, (0, "#R1013"), (9, "Hat \"Classic\"\nvariant"), (10, "1"), (11, "15.00"), (12, "SKU-2"));
        var csv = string.Join(',', headers) + "\r\n" + CsvRow(first) + "\r\n" + CsvRow(second) + "\r\n";

        var parsed = ShopifyOrderCsvParser.Parse(new StringReader(csv));

        var order = Assert.Single(parsed.Orders);
        Assert.Equal(2, parsed.FileRows);
        Assert.Equal(0, parsed.SkippedRows);
        Assert.Equal("#R1013", order.OrderNumber);
        Assert.Equal(DateTimeOffset.Parse("2026-07-07T21:42:00+03:00", CultureInfo.InvariantCulture), order.CreatedAt);
        Assert.Equal("TRY", order.Currency);
        Assert.Equal(140m, order.Total);
        Assert.Equal(10m, order.DiscountAmount);
        Assert.Equal("Ada Example", order.BillingAddress.Name);
        Assert.Equal("Street, building 2", order.BillingAddress.Address1);
        Assert.Equal(2, order.Lines.Count);
        Assert.Equal("Blue dress, small", order.Lines[0].Title);
        Assert.Equal("Hat \"Classic\"\nvariant", order.Lines[1].Title);
        Assert.Null(order.Refusal(money: true, identity: true));
    }

    [Fact]
    public void Parse_RejectsMissingRequiredColumnsAndFlagsConflictingOrderTotals()
    {
        Assert.Throws<FormatException>(() => ShopifyOrderCsvParser.Parse(new StringReader("Order,Lineitem name\r\n#1,Product\r\n")));

        const string conflicting = "Name,Currency,Total,Lineitem name\r\n#R1,TRY,10.00,Item A\r\n#R1,TRY,11.00,Item B\r\n";
        var parsed = ShopifyOrderCsvParser.Parse(new StringReader(conflicting));
        Assert.Contains("tutarsız", Assert.Single(parsed.Orders).Refusal(money: true, identity: true), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_RejectsMalformedQuotedCsv()
    {
        Assert.Throws<FormatException>(() => ShopifyOrderCsvParser.Parse(new StringReader("Name,Lineitem name\r\n#R1,\"not closed\r\n")));
    }

    [Fact]
    public void ImportedSnapshotSurvivesSparseRemoteSyncAndRetainsImportedLineValues()
    {
        var importedAt = DateTimeOffset.Parse("2026-09-23T12:00:00Z", CultureInfo.InvariantCulture);
        var importedCustomer = ShopifyOrderCsvSnapshotPolicy.ImportCustomer(
            "{}", "Ada Example", "buyer@example.test", null, "paid", "fulfilled", "card", 150m, 140m, 10m, "TRY", importedAt);
        var laterRemote = "{\"customerName\":null,\"email\":\"\",\"phone\":null}";
        var merged = ShopifyOrderCsvSnapshotPolicy.MergeRemoteSnapshot(laterRemote, importedCustomer);

        Assert.True(ShopifyOrderCsvSnapshotPolicy.HasImport(merged));
        Assert.Equal(150m, ShopifyOrderCsvSnapshotPolicy.ImportedAmount(merged, "grossTotal"));
        Assert.Equal(140m, ShopifyOrderCsvSnapshotPolicy.ImportedAmount(merged, "netTotal"));
        Assert.Contains("Ada Example", merged, StringComparison.Ordinal);
        Assert.Contains("buyer@example.test", merged, StringComparison.Ordinal);
        Assert.Equal((150m, 10m, 140m), ShopifyOrderCsvSnapshotPolicy.StandInAmounts(merged, "TRY", 140m, 10m, 140m));
        Assert.Null(ShopifyOrderCsvSnapshotPolicy.StandInAmounts(merged, "TRY", 900m, 0m, 900m));

        var importedLine = new ShopifyOrderCsvLine("SKU-1", "Blue dress", 60m);
        var source = ShopifyOrderCsvSnapshotPolicy.ImportLine("{}", importedLine, importedAt);
        var line = new OrderLine
        {
            Id = Guid.CreateVersion7(),
            TenantId = Guid.CreateVersion7(),
            OrderId = Guid.CreateVersion7(),
            ExternalLineId = "line-1",
            Sku = "SKU-1",
            TitleSnapshot = "Blue dress",
            RawStatus = "FULFILLED",
            SourceSnapshotJson = source,
            Version = 1
        };
        Assert.Equal("SKU-1", ShopifyOrderCsvSnapshotPolicy.PreserveRemoteSku("", line));
        Assert.Equal("SKU-1", ShopifyOrderCsvSnapshotPolicy.PreserveRemoteSku("SHOPIFY-LINE", line));
        Assert.Equal("Blue dress", ShopifyOrderCsvSnapshotPolicy.PreserveRemoteTitle("", line));
        Assert.Equal("Blue dress", ShopifyOrderCsvSnapshotPolicy.PreserveRemoteTitle("Shopify ürünü", line));
        Assert.Equal(60m, ShopifyOrderCsvSnapshotPolicy.ImportedAmount(source, "unitPrice"));
    }

    // The amount grammar (review of 22 Dec 2026, B04): digits and a point, no more decimals than the currency has. Anything that
    // could be read as another number is refused with its row and column, for the order's total and the line's price alike.
    [Theory]
    [InlineData("TRY", "12.50", "12.50")]
    [InlineData("TRY", "180.00", "180.00")]
    [InlineData("TRY", "1250", "1250")]
    [InlineData("TRY", "12.5", "12.5")]
    [InlineData("TRY", "0.00", "0.00")]
    [InlineData("", "12.50", "12.50")]
    [InlineData("KWD", "1.234", "1.234")]
    [InlineData("JPY", "1000.00", "1000.00")]
    [InlineData("TRY", "", null)]
    public void Parse_ReadsAPlainAmountAsItIs(string currency, string cell, string? expected)
    {
        var order = OneOrder(currency, cell);
        Assert.Null(order.Refusal(money: true, identity: true));
        decimal? amount = expected is null ? null : decimal.Parse(expected, CultureInfo.InvariantCulture);
        Assert.Equal((amount, amount), (order.Total, order.Lines[0].UnitPrice));
    }

    [Theory]
    [InlineData("TRY", "12,50")]
    [InlineData("TRY", "1.234")]
    [InlineData("", "1.234")]
    [InlineData("JPY", "12.50")]
    [InlineData("TRY", "1,234.56")]
    [InlineData("TRY", "1.234,56")]
    [InlineData("TRY", "1,2,3")]
    [InlineData("TRY", "12,50 TL")]
    [InlineData("TRY", "₺12.50")]
    [InlineData("TRY", "+5.00")]
    [InlineData("TRY", "-5.00")]
    [InlineData("TRY", "1E3")]
    [InlineData("TRY", ".50")]
    [InlineData("TRY", "5.")]
    [InlineData("TRY", "1 250.00")]
    [InlineData("TRY", "1234567890123.00")]
    [InlineData("TRY", "abc")]
    public void Parse_RefusesAnyOtherAmountNamingItsRowAndColumn(string currency, string cell)
    {
        var order = OneOrder(currency, cell);
        Assert.Equal(((decimal?)null, (decimal?)null), (order.Total, order.Lines[0].UnitPrice));
        Assert.Contains("CSV 2. satır, 'Total' sütunu: '" + cell, order.Refusal(money: true, identity: true));
        Assert.Contains("CSV 2. satır, 'Lineitem price' sütunu: '" + cell, order.Refusal(money: true, identity: true));
    }

    [Theory]
    [InlineData("TL")]
    [InlineData("Lira")]
    [InlineData("₺₺₺")]
    public void Parse_RefusesACurrencyThatIsNoCode(string currency) =>
        Assert.Contains("CSV 2. satır, 'Currency' sütunu: '" + currency, OneOrder(currency, "10.00").Refusal(money: true, identity: true));

    [Fact]
    public void Parse_ReportsAFewCellsOfAnOrderAndCountsTheRest()
    {
        var rows = string.Concat(Enumerable.Range(1, 5).Select(_ => "#1,Elbise,\"1,5\"\r\n"));
        var issue = Assert.Single(ShopifyOrderCsvParser.Parse(new StringReader("Name,Lineitem name,Lineitem price\r\n" + rows)).Orders).Refusal(money: true, identity: true);
        Assert.Contains("CSV 4. satır", issue);
        Assert.DoesNotContain("CSV 5. satır", issue);
        Assert.EndsWith("Aynı siparişte 2 hücre daha hatalı.", issue);
    }

    // An unquoted "12,50" is read under two columns: Total 12, Discount 50. Only the empty cells it pushes past the header show it.
    [Theory]
    [InlineData("Name,Lineitem name,Total,Discount Amount,Notes\r\n#1,Elbise,12,50,,\r\n", "CSV 2. satırında 6 hücre var, başlıkta 5")]
    [InlineData("Name,Lineitem name,Total,Discount Amount,Notes\r\n#1,Elbise,10.00,0.00,\r\n#2,Elbise,12,50,0,00,\r\n", "CSV 3. satırında 7 hücre var, başlıkta 5")]
    public void Parse_RefusesARowLongerThanTheHeader(string csv, string said) =>
        Assert.Contains(said, Assert.Throws<FormatException>(() => ShopifyOrderCsvParser.Parse(new StringReader(csv))).Message, StringComparison.Ordinal);

    // A tool that ends every row in a comma ends the header in one too.
    [Fact]
    public void Parse_ReadsAFileWhoseEveryRowEndsInAComma() =>
        Assert.Equal(12.50m, Assert.Single(ShopifyOrderCsvParser.Parse(new StringReader("Name,Lineitem name,Total,\r\n#1,Elbise,12.50,\r\n")).Orders).Total);

    // The columns hold 160 and 512 characters: a longer cell refuses its order, unless the SKU and name are not written.
    [Theory]
    [InlineData(160, 512, null)]
    [InlineData(161, 512, "'Lineitem sku' sütunu: en çok 160 karakter")]
    [InlineData(160, 513, "'Lineitem name' sütunu: en çok 512 karakter")]
    public void Parse_LimitsTheSkuAndTheNameToTheirColumns(int skuLength, int nameLength, string? said)
    {
        var csv = $"Name,Lineitem name,Lineitem sku\r\n#1,{new string('a', nameLength)},{new string('s', skuLength)}\r\n";
        var order = Assert.Single(ShopifyOrderCsvParser.Parse(new StringReader(csv)).Orders);
        if (said is null) Assert.Null(order.Refusal(money: true, identity: true));
        else Assert.Contains($"CSV 2. satır, {said}", order.Refusal(money: false, identity: true));
        Assert.Null(order.Refusal(money: true, identity: false));
    }

    // Subtotal, shipping and taxes are not imported, so what they hold refuses nothing.
    [Fact]
    public void Parse_IgnoresTheAmountsItDoesNotImport() =>
        Assert.Null(Assert.Single(ShopifyOrderCsvParser.Parse(new StringReader("Name,Lineitem name,Subtotal,Shipping,Taxes\r\n#1,Elbise,\"12,50\",abc,-1\r\n")).Orders).Refusal(money: true, identity: true));

    private static ShopifyOrderCsvOrder OneOrder(string currency, string cell) =>
        Assert.Single(ShopifyOrderCsvParser.Parse(new StringReader($"Name,Currency,Lineitem name,Total,Lineitem price\r\n#1,{currency},Elbise,\"{cell}\",\"{cell}\"\r\n")).Orders);

    // The export's columns in the order Shopify documents them (help.shopify.com, "Exporting orders", read 22 Dec 2026): 71, with
    // Phone at positions 2 and 67. No real export file was at hand; the page does not state the number format.
    private static readonly string[] DocumentedHeaders =
    [
        "Name", "Phone", "Email", "Financial Status", "Paid at", "Fulfillment Status", "Fulfilled at", "Accepts Marketing", "Currency", "Subtotal",
        "Shipping", "Taxes", "Total", "Discount Code", "Discount Amount", "Shipping Method", "Created at", "Lineitem quantity", "Lineitem name",
        "Lineitem price", "Lineitem compare at price", "Lineitem sku", "Lineitem requires shipping", "Lineitem taxable", "Lineitem fulfillment status",
        "Billing Name", "Billing Street", "Billing Address1", "Billing Address2", "Billing Company", "Billing City", "Billing Zip", "Billing Province",
        "Billing Province Name", "Billing Country", "Billing Phone", "Shipping Name", "Shipping Street", "Shipping Address1", "Shipping Address2",
        "Shipping Company", "Shipping City", "Shipping Zip", "Shipping Province", "Shipping Province Name", "Shipping Country", "Shipping Phone", "Notes",
        "Note Attributes", "Cancelled at", "Payment Method", "Payment Reference (deprecated)", "Payment References", "Refunded Amount", "Vendor",
        "Outstanding Balance", "Employee", "Location", "Device ID", "Id", "Tags", "Risk Level", "Source", "Lineitem discount", "Tax 1 Name",
        "Tax 1 Value", "Phone", "Payment ID", "Payment terms", "Next payment due at", "Checkout fees"
    ];

    [Theory]
    [InlineData("0555 111", "0555 222", "0555 111")]
    [InlineData("", "0555 222", "0555 222")]
    [InlineData("0555 111", "", "0555 111")]
    public void Parse_ReadsShopifysDocumentedColumnsWithPhoneNamedTwice(string first, string second, string expected)
    {
        Assert.Equal(71, DocumentedHeaders.Length);
        int At(string name) => Array.IndexOf(DocumentedHeaders, name);
        var row = Row(DocumentedHeaders.Length, (At("Name"), "#1001"), (1, first), (66, second), (At("Currency"), "TRY"), (At("Total"), "140.00"),
            (At("Discount Amount"), "10.00"), (At("Lineitem name"), "Elbise"), (At("Lineitem price"), "150.00"), (At("Lineitem sku"), "SKU-1"), (At("Billing City"), "Ankara"));

        var order = Assert.Single(ShopifyOrderCsvParser.Parse(new StringReader(string.Join(',', DocumentedHeaders) + "\r\n" + CsvRow(row) + "\r\n")).Orders);

        Assert.Null(order.Refusal(money: true, identity: true));
        Assert.Equal((expected, "Ankara", 140m, 10m, 150m, "SKU-1"), (order.Phone, order.BillingAddress.City, order.Total, order.DiscountAmount, order.Lines[0].UnitPrice, order.Lines[0].Sku));
    }

    [Theory]
    [InlineData("Name")]
    [InlineData("Id")]
    [InlineData("Currency")]
    [InlineData("Total")]
    [InlineData("discount amount")]
    [InlineData("Lineitem price")]
    [InlineData("Lineitem quantity")]
    [InlineData("Lineitem sku")]
    [InlineData("Lineitem name")]
    [InlineData("Tax 1 Value")]
    public void Parse_RefusesAFileThatNamesAnAmountOrIdentityColumnTwice(string header)
    {
        var failure = Assert.Throws<FormatException>(() => ShopifyOrderCsvParser.Parse(new StringReader($"Name,Lineitem name,{header},{header}\r\n#1,Elbise,1,1\r\n")));
        Assert.Contains($"'{header}' başlığı birden fazla kez", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    // gross = net + discount, the three together or none (B05), in the kept fallback too.
    [Fact]
    public void KeptAmounts_AreACompleteSetOrNothing()
    {
        var now = DateTimeOffset.Parse("2026-12-22T09:00:00Z", CultureInfo.InvariantCulture);
        string Import(string current, decimal? gross, decimal? net, decimal? discount, bool clear = false) =>
            ShopifyOrderCsvSnapshotPolicy.ImportCustomer(current, null, null, null, null, null, null, gross, net, discount, "TRY", now, clear);
        var complete = Import("{}", 110m, 100m, 10m);

        // Kept for a read without amounts; a read that adds up always wins, one that only shares the net amount too.
        Assert.Equal((110m, 10m, 100m), ShopifyOrderCsvSnapshotPolicy.StandInAmounts(complete, "TRY", 0m, 0m, 0m));
        Assert.Null(ShopifyOrderCsvSnapshotPolicy.StandInAmounts(complete, "TRY", 100m, 10m, 90m));
        // Never in another currency than the read's.
        Assert.Null(ShopifyOrderCsvSnapshotPolicy.StandInAmounts(complete, "USD", 0m, 0m, 0m));
        // A newer file with a part of the amounts drops the older discount with the rest; one without amounts leaves the set.
        var cleared = Import(complete, null, null, null, clear: true);
        Assert.Null(ShopifyOrderCsvSnapshotPolicy.ImportedAmount(cleared, "discountAmount"));
        Assert.Null(ShopifyOrderCsvSnapshotPolicy.StandInAmounts(cleared, "TRY", 0m, 0m, 0m));
        Assert.Equal(complete, Import(complete, null, null, null));
        // A set an earlier version kept without its discount (100 / unknown / 100) no longer overwrites a right read.
        const string old = """{"shopifyCsvImport":{"source":"SHOPIFY_CSV","grossTotal":100,"netTotal":100}}""";
        Assert.Null(ShopifyOrderCsvSnapshotPolicy.StandInAmounts(old, "TRY", 110m, 10m, 100m));
    }

    [Fact]
    public void NormalizeOrderNumberIgnoresHashAndWhitespace()
    {
        Assert.Equal("R1013", ShopifyOrderCsvParser.NormalizeOrderNumber(" # R10 13 "));
    }

    private static string[] Row(int length, params (int Index, string Value)[] values)
    {
        var row = Enumerable.Repeat("", length).ToArray();
        foreach (var (index, value) in values) row[index] = value;
        return row;
    }

    private static string CsvRow(IEnumerable<string> row) => string.Join(',', row.Select(value =>
        value.Contains(',') || value.Contains('"') || value.Contains('\r') || value.Contains('\n')
            ? $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\""
            : value));
}
