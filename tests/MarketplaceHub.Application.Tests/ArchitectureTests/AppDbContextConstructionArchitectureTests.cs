using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// ARC-011 F5: a context made with `new` carries no tenant scope: neither the tenant filter nor the write guard and the scope requirement
// (TenantIsolationChecks) sees it. Every place that makes one is named here with what keeps its tenants apart; a new place fails
// until it takes the container's context (AppDbContext.Beside gives a second one with the same scope) or is listed with its reason.
public sealed class AppDbContextConstructionArchitectureTests
{
    private const string Persistence = "src/MarketplaceHub.Infrastructure/Persistence/";

    private static readonly Dictionary<string, (int Count, string Reason)> Allowed = new(StringComparer.Ordinal)
    {
        [Persistence + "AppDbContextFactory.cs"] = (1, "EF's design-time tools build the model with it; it reads no tenant row."),
        [Persistence + "DatabaseMigrator.cs"] = (1, "Migrations change the schema of every tenant's tables."),
        [Persistence + "LeaseControlDatabase.cs"] = (1, "The lease writes run on a pool of their own; each names the leased job's tenant with its id (JobStateMachine.JobOf, JobLeaseService.AttemptOf)."),
        [Persistence + "OfferWriteModel.cs"] = (1, "Reads the model's table and column names only; it opens no connection."),
        [Persistence + "OfferWriteModel.Decision.cs"] = (2, "Two reads on a connection and time limit of their own, each with the job's tenant and connection in its condition."),
    };

    [Fact]
    public void A_context_without_a_tenant_scope_is_made_only_where_it_is_named()
    {
        var made = ArchitectureSource.Files("src")
            .Select(x => (x.File, Count: Regex.Matches(x.Code, @"\bnew\s+AppDbContext\s*\(").Count))
            .Where(x => x.Count > 0).ToDictionary(x => x.File, x => x.Count, StringComparer.Ordinal);
        Assert.Equal(Allowed.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => (x.Key, x.Value.Count)), made.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => (x.Key, x.Value)));
        Assert.All(Allowed.Values, x => Assert.True(x.Reason.Length > 40));
    }
}
