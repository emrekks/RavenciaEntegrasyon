using MarketplaceHub.Api.Catalog;
using MarketplaceHub.Api.Marketplace;
using MarketplaceHub.Application;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// L34-09: small texts the API writes itself.
public sealed class ApiSmallTextTests
{
    // 21:30 UTC is already the next day in Istanbul.
    [Theory]
    [InlineData(ProductTransferExportFilter.All, "urunler-20261224.xlsx")]
    [InlineData(ProductTransferExportFilter.MissingCost, "urunler-maliyet-eksik-20261224.xlsx")]
    [InlineData(ProductTransferExportFilter.MissingDesi, "urunler-desi-eksik-20261224.xlsx")]
    public void TheProductExportIsNamedByTheIstanbulDay(ProductTransferExportFilter filter, string expected) =>
        Assert.Equal(expected, ProductTransferEndpoints.ExportFileName(filter, DateTimeOffset.Parse("2026-12-23T21:30:00Z", System.Globalization.CultureInfo.InvariantCulture)));

    [Theory]
    [InlineData(0, "İstek işlem anahtarı olmadan geldi; sayfayı yenileyip yeniden deneyin.")]
    [InlineData(201, "İstekteki işlem anahtarı çok uzun (en fazla 200 karakter); sayfayı yenileyip yeniden deneyin.")]
    public void ARefusedQuestionKeySaysWhetherItIsMissingOrTooLong(int length, string expected)
    {
        var http = new DefaultHttpContext();
        if (length > 0) http.Request.Headers["Idempotency-Key"] = new string('k', length);
        Assert.Equal(expected, QuestionEndpoints.RefusedKeyMessage(http));
    }

    [Fact]
    public void ARefusedQuestionKeySentTwiceWithTwoValuesSaysSo()
    {
        var http = new DefaultHttpContext();
        http.Request.Headers["Idempotency-Key"] = "a";
        http.Request.Headers["X-Idempotency-Key"] = "b";
        Assert.Equal("İstekte birbirinden farklı iki işlem anahtarı var; sayfayı yenileyip yeniden deneyin.", QuestionEndpoints.RefusedKeyMessage(http));
    }
}
