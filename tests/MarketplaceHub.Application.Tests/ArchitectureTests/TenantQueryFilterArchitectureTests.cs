using System.Text.RegularExpressions;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// ARC-011 F2: the global tenant filter (TenantQueryFilter) is passed only on purpose and only where the registry says why.
//   - No production code calls EF's IgnoreQueryFilters itself: the one call is inside TenantQueryFilter.AcrossTenants, which ignores the
//     tenant filter only (by its name), never another filter.
//   - Every AcrossTenants call names its paths as string literals, and each is registered: a tenant filter shadow known path that reads
//     every tenant or comes before the tenant (TenantFilterShadowKnownPaths, AllTenants / BeforeTenant, the shadow's list is the source),
//     or a TenantQueryFilter.Crossings entry with its reason.
//   - Every registered path is named by a call: the list and the code cannot drift apart (a new all-tenant path is marked in the code in the
//     same change that lists it).
public sealed partial class TenantQueryFilterArchitectureTests
{
    private const string Helper = "src/MarketplaceHub.Infrastructure/Persistence/TenantQueryFilter.cs";
    private const int MinimumReasonLength = 15;

    [GeneratedRegex(@"\bIgnoreQueryFilters\s*\(")]
    private static partial Regex IgnoreCall();

    [GeneratedRegex(@"\.AcrossTenants\s*\(")]
    private static partial Regex AcrossCall();

    [GeneratedRegex(@"^\s*""([A-Za-z0-9]+@[A-Za-z0-9_]+\.[A-Za-z0-9_]+)""\s*$")]
    private static partial Regex PathLiteral();

    private sealed record Call(string File, int Line, IReadOnlyList<string> Paths, string Raw);

    // The calls in src, read from the original text (the code-only copy keeps the literals' letters but loses their dots and at-signs).
    private static List<Call> Calls()
    {
        var calls = new List<Call>();
        foreach (var (file, code) in ArchitectureSource.Files("src"))
        {
            if (file == Helper) continue;
            var original = File.ReadAllText(Path.Combine(TestRepository.Root(), file));
            foreach (Match match in AcrossCall().Matches(code))
            {
                var open = match.Index + match.Length;
                var close = original.IndexOf(')', open);
                var raw = original[open..close];
                var paths = raw.Split(',').Select(part => PathLiteral().Match(part.Replace("\n", " ", StringComparison.Ordinal).Replace("\r", " ", StringComparison.Ordinal)))
                    .Select(literal => literal.Success ? literal.Groups[1].Value : "").ToList();
                calls.Add(new Call(file, ArchitectureSource.LineOf(code, match.Index), paths, raw.Trim()));
            }
        }
        return calls;
    }

    [Fact]
    public void Production_code_never_calls_IgnoreQueryFilters_outside_the_marked_helper()
    {
        var bare = ArchitectureSource.Files("src")
            .Where(x => x.File != Helper)
            .SelectMany(x => IgnoreCall().Matches(x.Code).Select(match => $"{x.File}:{ArchitectureSource.LineOf(x.Code, match.Index)}"))
            .ToList();
        Assert.True(bare.Count == 0, "IgnoreQueryFilters outside TenantQueryFilter.AcrossTenants (ARC-011 F2): pass the tenant filter with "
            + ".AcrossTenants(\"Entity@Type.Method\") naming a registered path (TenantFilterShadowKnownPaths AllTenants/BeforeTenant, or TenantQueryFilter.Crossings):\n    "
            + string.Join("\n    ", bare));
    }

    [Fact]
    public void Every_AcrossTenants_call_names_registered_paths_as_literals()
    {
        var calls = Calls();
        Assert.NotEmpty(calls);
        var wrong = calls.Where(call => call.Paths.Count == 0 || call.Paths.Any(path => path.Length == 0 || !TenantQueryFilter.IsRegistered(path)))
            .Select(call => $"{call.File}:{call.Line} AcrossTenants({call.Raw})").ToList();
        Assert.True(wrong.Count == 0, "A read past the tenant filter must name its path as a string literal \"Entity@Type.Method\" registered in TenantFilterShadowKnownPaths "
            + "(AllTenants or BeforeTenant) or in TenantQueryFilter.Crossings, with its reason (ARC-011 F2):\n    " + string.Join("\n    ", wrong));
    }

    [Fact]
    public void Every_registered_path_is_marked_in_the_code()
    {
        var named = Calls().SelectMany(call => call.Paths).ToHashSet(StringComparer.Ordinal);
        var registered = TenantFilterShadowKnownPaths.Paths
            .Where(x => x.Value.Category is TenantFilterShadowKnownPaths.AllTenants or TenantFilterShadowKnownPaths.BeforeTenant)
            .Select(x => x.Key).Concat(TenantQueryFilter.Crossings.Keys);
        var unmarked = registered.Where(path => !named.Contains(path)).Order(StringComparer.Ordinal).ToList();
        Assert.True(unmarked.Count == 0, "These paths read across tenants on purpose but no query names them with .AcrossTenants(...): with the tenant filter on "
            + "they would see only the scope's tenant. Mark the query (or remove the entry when the path is gone):\n    " + string.Join("\n    ", unmarked));
    }

    [Fact]
    public void A_crossing_says_why_names_an_entity_of_the_model_and_is_not_a_known_path_too()
    {
        using var db = DashboardOrderVisibilityTests.MetadataOnlyContext();
        var entities = db.Model.GetEntityTypes().Select(x => x.ClrType.Name).ToHashSet(StringComparer.Ordinal);
        var wrong = TenantQueryFilter.Crossings
            .Where(x => !Regex.IsMatch(x.Key, @"^[A-Za-z0-9]+@[A-Za-z0-9_]+\.[A-Za-z0-9_]+$") || !entities.Contains(x.Key[..x.Key.IndexOf('@')])
                || string.IsNullOrWhiteSpace(x.Value) || x.Value.Trim().Length < MinimumReasonLength || TenantFilterShadowKnownPaths.Paths.ContainsKey(x.Key))
            .Select(x => x.Key).ToList();
        Assert.True(wrong.Count == 0, "These TenantQueryFilter.Crossings entries are not Entity@Type.Method of a model entity, lack a reason, or repeat a known path: "
            + string.Join(", ", wrong));
    }
}
