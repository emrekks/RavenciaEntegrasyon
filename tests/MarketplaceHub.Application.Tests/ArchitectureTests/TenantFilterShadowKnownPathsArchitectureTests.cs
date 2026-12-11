using System.Reflection;
using System.Text.RegularExpressions;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// ARC-011, F1: the shadow's list of legitimate paths (TenantFilterShadowKnownPaths, production code) is a list somebody looked at. An entry
// names its category and a real reason, is written once, points at an entity of the model and at a method that still exists: a path that was
// renamed or deleted leaves a dead entry that would hide a new pair under the old name, so it is refused here.
public sealed class TenantFilterShadowKnownPathsArchitectureTests
{
    private static readonly string[] Categories = [TenantFilterShadowKnownPaths.AllTenants, TenantFilterShadowKnownPaths.IdBound, TenantFilterShadowKnownPaths.BeforeTenant];
    private static readonly string[] ProductionAssemblies = ["MarketplaceHub.Infrastructure", "MarketplaceHub.Application", "MarketplaceHub.Api", "MarketplaceHub.Worker", "MarketplaceHub.Domain"];
    private const int MinimumReasonLength = 15;

    private static (string Entity, string Type, string Method) Split(string key)
    {
        var match = Regex.Match(key, @"^([A-Za-z0-9]+)@([A-Za-z0-9_]+)\.([A-Za-z0-9_]+)$");
        Assert.True(match.Success, $"\"{key}\" is not Entity@Type.Method");
        return (match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value);
    }

    [Fact]
    public void Every_entry_names_a_known_category_and_a_real_reason()
    {
        var weak = TenantFilterShadowKnownPaths.Paths
            .Where(x => !Categories.Contains(x.Value.Category) || string.IsNullOrWhiteSpace(x.Value.Reason) || x.Value.Reason.Trim().Length < MinimumReasonLength)
            .Select(x => x.Key).Order(StringComparer.Ordinal).ToList();
        Assert.True(weak.Count == 0, "These TenantFilterShadowKnownPaths entries lack a known category (" + string.Join(", ", Categories) + ") or a reason of at least "
            + $"{MinimumReasonLength} characters (why the query is legitimate without a TenantId condition):\n    " + string.Join("\n    ", weak));
    }

    [Fact]
    public void An_entry_is_written_once_and_names_an_entity_of_the_model()
    {
        var source = File.ReadAllText(Path.Combine(TestRepository.Root(), "src", "MarketplaceHub.Infrastructure", "Persistence", "TenantFilterShadowKnownPaths.cs"));
        var written = Regex.Matches(source, @"^\s*\[""([^""]+)""\]\s*=", RegexOptions.Multiline).Select(x => x.Groups[1].Value).ToList();
        var twice = written.GroupBy(x => x, StringComparer.Ordinal).Where(x => x.Count() > 1).Select(x => x.Key).ToList();
        Assert.True(twice.Count == 0, "Written twice in TenantFilterShadowKnownPaths (the later one silently wins): " + string.Join(", ", twice));
        Assert.Equal(written.Count, TenantFilterShadowKnownPaths.Paths.Count);

        using var db = DashboardOrderVisibilityTests.MetadataOnlyContext();
        var entities = db.Model.GetEntityTypes().Select(x => x.ClrType.Name).ToHashSet(StringComparer.Ordinal);
        var unknownEntity = TenantFilterShadowKnownPaths.Paths.Keys.Where(key => !entities.Contains(Split(key).Entity)).Order(StringComparer.Ordinal).ToList();
        Assert.True(unknownEntity.Count == 0, "These entries name an entity that is not in the model: " + string.Join(", ", unknownEntity));
    }

    [Fact]
    public void Every_entry_names_a_method_that_still_exists_in_our_code()
    {
        var types = ProductionAssemblies.Select(Assembly.Load).SelectMany(x => x.GetTypes())
            .Where(x => !x.Name.StartsWith('<') && !x.Name.Contains("DisplayClass", StringComparison.Ordinal))
            .ToLookup(x => x.Name, StringComparer.Ordinal);
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var dead = TenantFilterShadowKnownPaths.Paths.Keys.Select(key => (Key: key, Parts: Split(key)))
            .Where(x => !types[x.Parts.Type].Any(type => type.GetMethods(All).Any(method => method.Name == x.Parts.Method)))
            .Select(x => x.Key).Order(StringComparer.Ordinal).ToList();
        Assert.True(dead.Count == 0, "These TenantFilterShadowKnownPaths entries name a type or method that no longer exists (renamed or removed: update or delete the entry):\n    "
            + string.Join("\n    ", dead));
    }
}
