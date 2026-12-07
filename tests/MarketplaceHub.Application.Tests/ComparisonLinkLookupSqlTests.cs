using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// PRF-016: the comparison's link lookup is written in SQL as the very expressions the PerformanceAuditIndexes migration
// indexes; a translation that changed them (lower(), trim() instead of btrim()) would silently go back to reading every link
// of the connection on every page.
public sealed class ComparisonLinkLookupSqlTests
{
    [Fact]
    public void TheLookupUsesTheIndexedExpressions()
    {
        using var db = DashboardOrderVisibilityTests.MetadataOnlyContext();
        var sql = MarketplaceComparisonJob.LinksByCode(db, Guid.NewGuid(), Guid.NewGuid(), ["ABC"]).ToQueryString();
        // Npgsql trims the characters string.Trim() trims for this provider: space, tab, newline, carriage return.
        const string trimmed = "E' \\t\\n\\r'";
        var migration = File.ReadAllText(Path.Combine(RepoRoot(), "src", "MarketplaceHub.Infrastructure", "Persistence", "Migrations", "20261206234519_PerformanceAuditIndexes.cs"));
        foreach (var column in new[] { "ExternalId", "ExternalSku", "ExternalBarcode" })
        {
            Assert.Contains($"upper(btrim(m.\"{column}\", {trimmed}))", sql, StringComparison.Ordinal);
            // The migration's C# string writes each backslash and quote escaped.
            Assert.Contains($"upper(btrim(\\\"{column}\\\", {trimmed.Replace("\\", "\\\\", StringComparison.Ordinal)}))", migration, StringComparison.Ordinal);
        }
        Assert.Contains("m.\"ExternalSku\" IS NOT NULL", sql, StringComparison.Ordinal);
        Assert.Contains("m.\"ExternalBarcode\" IS NOT NULL", sql, StringComparison.Ordinal);
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "MarketplaceHub.sln"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
