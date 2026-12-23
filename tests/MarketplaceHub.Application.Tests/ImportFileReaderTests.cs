using System.Text;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Imports;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// K9: CSV files as Turkish users save them (Excel: ';' and Windows-1254, quoted multi-line descriptions), read as the
// products Excel import reads them (ProductTransferFileParser: DecodeCsv, SniffDelimiter, ParseCsvRecords).
public sealed class ImportFileReaderTests
{
    // The header first; a row's number is the line it starts on.
    private static List<(int RowNumber, List<string> Cells)> Read(byte[] bytes)
    {
        var text = ImportFileReader.DecodeCsv(new MemoryStream(bytes));
        return ImportFileReader.ParseCsvRecords(text, ImportFileReader.SniffDelimiter(text)).ToList();
    }

    [Fact]
    public void SemicolonFile_InWindows1254_IsRead()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var rows = Read(Encoding.GetEncoding(1254).GetBytes("Ürün;SKU;Stok\r\nİpek Şal;ŞAL-1;5\r\n"));

        Assert.Equal(2, rows.Count);
        Assert.Equal(["Ürün", "SKU", "Stok"], rows[0].Cells);
        Assert.Equal(["İpek Şal", "ŞAL-1", "5"], rows[1].Cells);
    }

    [Fact]
    public void QuotedFieldsMaySpanLinesAndHoldTheDelimiter()
    {
        var rows = Read([.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes("Ürün,SKU,Açıklama\n\"Gömlek, mavi\",G-1,\"İlk satır\nikinci \"\"satır\"\"\"\nPantolon,P-1,Düz\n")]);

        Assert.Equal(3, rows.Count);
        Assert.Equal("Ürün", rows[0].Cells[0]);
        Assert.Equal(["Gömlek, mavi", "G-1", "İlk satır\nikinci \"satır\""], rows[1].Cells);
        Assert.Equal(2, rows[1].RowNumber);
        Assert.Equal(4, rows[2].RowNumber);
        Assert.Equal("P-1", rows[2].Cells[1]);
    }

    [Fact]
    public void TabDelimitedFile_IsRecognised() => Assert.Equal(["Kazak", "K-1"], Read(Encoding.UTF8.GetBytes("Ürün\tSKU\nKazak\tK-1\n"))[1].Cells);

    // Plain signed numbers, a phone number and a lone "-" are kept as written.
    [Theory]
    [InlineData("-5", false)]
    [InlineData("-", false)]
    [InlineData("+90 532 000 00 00", false)]
    [InlineData("=1+1", true)]
    [InlineData("@SUM(A1)", true)]
    [InlineData("-cmd|calc", true)]
    public void SignedNumbersAreNoFormula(string value, bool formula) => Assert.Equal(formula, ImportFileReader.LooksLikeFormula(value));

    [Fact]
    public void UnclosedQuote_IsReportedWithItsLine()
    {
        var error = Assert.Throws<InvalidDataException>(() => Read(Encoding.UTF8.GetBytes("Ürün,SKU\nA,A-1\n\"B,B-1\n")));
        Assert.Contains("satır 3", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void QuoteInsideAnUnquotedField_IsALiteralCharacter()
    {
        var rows = Read(Encoding.UTF8.GetBytes("Ürün;SKU;Stok\n24\" Monitör;M-24;3\nKlavye;K-1; \"5\"\n"));

        Assert.Equal(3, rows.Count);
        Assert.Equal(["24\" Monitör", "M-24", "3"], rows[1].Cells);
        Assert.Equal(["Klavye", "K-1", "5"], rows[2].Cells);
    }

    [Fact]
    public void Utf16AndUtf8ByteOrderMarks_AreDecodedAndDropped()
    {
        const string content = "Ürün\tSKU\nİpek Şal\tŞAL-1\n";
        foreach (var encoding in new[] { Encoding.Unicode, Encoding.BigEndianUnicode })
        {
            var rows = Read([.. encoding.GetPreamble(), .. encoding.GetBytes(content)]);
            Assert.Equal(["Ürün", "SKU"], rows[0].Cells);
            Assert.Equal(["İpek Şal", "ŞAL-1"], rows[1].Cells);
        }

        // A UTF-8 BOM in front of bytes that are not valid UTF-8 (Windows-1254 body) is not left in the header.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var mixed = Read([.. Encoding.UTF8.GetPreamble(), .. Encoding.GetEncoding(1254).GetBytes("Ürün;SKU\nŞal;Ş-1\n")]);
        Assert.Equal("Ürün", mixed[0].Cells[0]);
        Assert.Equal("Ş-1", mixed[1].Cells[1]);
    }

    [Theory]
    [InlineData("{\"DefaultVatRate\":20}", "20")]
    [InlineData("{\"DefaultVatRate\":\"10\"}", "10")]
    [InlineData("{\"DefaultVatRate\":120}", null)]
    [InlineData("{}", null)]
    [InlineData("not json", null)]
    public void ConnectionDefaultVatRate_IsReadFromSettings(string json, string? expected) =>
        Assert.Equal(expected is null ? null : decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), ConnectionDefaults.VatRate(json));

    // A card opened from a marketplace listing takes the rate most of its variants carry; a listing without one
    // leaves the card's VAT unknown instead of the offers' 0.
    [Fact]
    public void ImportedListingVat_IsTheVariantsRateOrUnknown()
    {
        static RemoteCatalogVariant Variant(string id, decimal? vatRate) => new(id, id, null, null, new Dictionary<string, string>(), false, 100m, 120m, vatRate, 1m, "TRY", "{}");
        static RemoteCatalogProduct Listing(params RemoteCatalogVariant[] variants) => new("p", null, "Ürün", "", null, null, null, null, [], variants, "{}");

        Assert.Equal(20m, MarketplaceHub.Infrastructure.Persistence.CatalogImportService.ListingVatRate(Listing(Variant("a", 20m), Variant("b", null), Variant("c", 20m), Variant("d", 10m))));
        Assert.Equal(10m, MarketplaceHub.Infrastructure.Persistence.CatalogImportService.ListingVatRate(Listing(Variant("a", null), Variant("b", 10m))));
        Assert.Null(MarketplaceHub.Infrastructure.Persistence.CatalogImportService.ListingVatRate(Listing(Variant("a", null), Variant("b", 150m))));
        Assert.Null(MarketplaceHub.Infrastructure.Persistence.CatalogImportService.ListingVatRate(Listing()));
    }
}
