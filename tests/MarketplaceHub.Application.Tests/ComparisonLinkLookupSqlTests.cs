using System.Text.RegularExpressions;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// PRF-016: the comparison's link lookup is written in SQL as the very expressions the PerformanceAuditIndexes migration
// indexes; a translation that changed them (lower(), trim() instead of btrim()) would silently go back to reading every link
// of the connection on every page. 11 Dec 2026: and the three keys are three queries joined by UNION, not one WHERE with
// OR: PostgreSQL did not answer the OR form from the indexes (it read the whole connection, 3 ms for 40 rows).
public sealed class ComparisonLinkLookupSqlTests
{
    [Fact]
    public void TheLookupUsesTheIndexedExpressions_OneKeyPerQuery()
    {
        using var db = DashboardOrderVisibilityTests.MetadataOnlyContext();
        var sql = MarketplaceComparisonJob.LinksByCode(db, Guid.NewGuid(), Guid.NewGuid(), ["ABC"]).ToQueryString();
        // Npgsql trims the characters string.Trim() trims for this provider: space, tab, newline, carriage return.
        const string trimmed = "E' \\t\\n\\r'";
        var migration = File.ReadAllText(Path.Combine(RepoRoot(), "src", "MarketplaceHub.Infrastructure", "Persistence", "Migrations", "20261206234519_PerformanceAuditIndexes.cs"));
        foreach (var column in new[] { "ExternalId", "ExternalSku", "ExternalBarcode" })
        {
            // Each key is its own SELECT of the union, under the tenant and store of the lookup (the table alias differs per SELECT).
            Assert.Matches($"upper\\(btrim\\(\\w+\\.\"{column}\", {Regex.Escape(trimmed)}\\)\\) = ANY", sql);
            // The migration's C# string writes each backslash and quote escaped.
            Assert.Contains($"upper(btrim(\\\"{column}\\\", {trimmed.Replace("\\", "\\\\", StringComparison.Ordinal)}))", migration, StringComparison.Ordinal);
        }
        Assert.Equal(2, Regex.Matches(sql, @"\bUNION\b").Count);
        Assert.Equal(3, Regex.Matches(sql, "\"TenantId\" = @tenantId AND \\w+\\.\"ConnectionId\" = @connectionId").Count);
        Assert.DoesNotContain(" OR ", sql, StringComparison.Ordinal);
        Assert.Contains("\"ExternalSku\" IS NOT NULL", sql, StringComparison.Ordinal);
        Assert.Contains("\"ExternalBarcode\" IS NOT NULL", sql, StringComparison.Ordinal);
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "MarketplaceHub.sln"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
