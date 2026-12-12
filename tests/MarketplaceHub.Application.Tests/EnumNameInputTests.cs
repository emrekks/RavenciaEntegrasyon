using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Imports;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Enum.TryParse(value, true, …) alone also reads a number ("7", "-1") or a comma list ("Csv, Xlsx") from outside text, so
// an undefined value could be written or a filter other than the one named applied. Outside text is read by its defined
// NAME only, in any case, with surrounding blanks (13 Dec 2026).
public sealed class EnumNameInputTests
{
    // A context that never connects: every case below is refused before the first query.
    private static AppDbContext UnreachableDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=127.0.0.1;Port=1;Database=unused;Timeout=1").Options);

    private static CursorCodec Cursors() => new(new EphemeralDataProtectionProvider(), TimeProvider.System);

    [Theory]
    [InlineData("Csv", true, ImportSourceType.Csv)]
    [InlineData("XLSX", true, ImportSourceType.Xlsx)]
    [InlineData(" marketplace ", true, ImportSourceType.Marketplace)]
    [InlineData("7", false, default(ImportSourceType))]
    [InlineData("-1", false, default(ImportSourceType))]
    [InlineData("1", false, default(ImportSourceType))]
    [InlineData("Csv, Xlsx", false, default(ImportSourceType))]
    [InlineData("Csv,Xlsx", false, default(ImportSourceType))]
    [InlineData("", false, default(ImportSourceType))]
    [InlineData(null, false, default(ImportSourceType))]
    [InlineData("JSON", false, default(ImportSourceType))]
    public void EnumNames_ReadsADefinedNameOnly(string? value, bool expected, ImportSourceType parsed)
    {
        Assert.Equal(expected, EnumNames.TryParse<ImportSourceType>(value, out var result));
        Assert.Equal(parsed, result);
    }

    [Theory]
    [InlineData("7")]
    [InlineData("-1")]
    [InlineData("Csv, Xlsx")]
    public async Task ImportCreate_RefusesANumberOrACommaListAsItsSource(string sourceType)
    {
        await using var db = UnreachableDb();
        var service = new ImportService(db, null!, Cursors(), TimeProvider.System, new ConfigurationBuilder().Build());

        var result = await service.CreateAsync(Guid.CreateVersion7(), new CreateImportCommand(sourceType, null), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("VALIDATION_FAILED", result.Error!.Code);
        Assert.True(result.Error.FieldErrors!.ContainsKey("sourceType"));
    }

    [Theory]
    [InlineData("7")]
    [InlineData("-1")]
    [InlineData("1")]
    [InlineData("Pass, Damaged")]
    public async Task ReturnDisposition_RefusesANumberOrACommaList(string disposition)
    {
        await using var db = UnreachableDb();
        var service = new MarketplaceSalesService(db, Cursors(), new ConfigurationBuilder().Build(), null!, null!, null!, null!, TimeProvider.System);

        var result = await service.ApplyDispositionAsync(Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(),
            new ReturnDispositionCommand(Guid.CreateVersion7(), disposition, 1, "test"), "enum-name-key", "enum-name", CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("VALIDATION_FAILED", result.Error!.Code);
        Assert.True(result.Error.FieldErrors!.ContainsKey("disposition"));
    }

    // The Returns screen's stock decision options send server names: NOT_RECEIVED was refused, so "Teslim Alınmadı"
    // never saved. Every option is a ReturnStockDispositionKind name and every kind has an option.
    [Fact]
    public void ReturnDispositionOptions_OnTheWebAreTheServerNames()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "MarketplaceHub.sln"))) root = root.Parent;
        var source = File.ReadAllText(Path.Combine(root!.FullName, "src", "MarketplaceHub.Web", "src", "features", "marketplace", "returns", "return-disposition-options.ts"));
        var values = System.Text.RegularExpressions.Regex.Matches(source, @"value: '([^']*)'").Select(match => match.Groups[1].Value).ToList();

        Assert.Equal(Enum.GetValues<ReturnStockDispositionKind>().Length, values.Count);
        var kinds = values.Select(value => EnumNames.TryParse<ReturnStockDispositionKind>(value, out var kind) ? kind : (ReturnStockDispositionKind?)null).ToList();
        Assert.DoesNotContain(null, kinds);
        Assert.Equal(Enum.GetValues<ReturnStockDispositionKind>().Order(), kinds.Select(kind => kind!.Value).Order());
    }

    [Theory]
    [InlineData("New, Processing")]
    [InlineData("READY_TO_SHIP,SHIPPED")]
    public void ShipmentStatusFilter_RefusesACommaList(string value)
    {
        Assert.Null(ShipmentService.ShipmentStatusFilter(value));
    }
}
