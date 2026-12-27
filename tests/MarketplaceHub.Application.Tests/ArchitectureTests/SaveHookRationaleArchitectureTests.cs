using System.Reflection;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// ARC-002 closing (19 Dec 2026): the audit found hidden rules in SaveChanges. What stays there is not hidden: every step with a side
// effect is named and ordered (SaveHooks.Pipeline, SaveHooksArchitectureTests), traced by name in a real save (SaveHookTrace), given a
// failure policy and a budget (SaveHookPolicies), and here: says why it stays in the save and names the test that pins what it does
// (SaveHooks.KeptInSave), the same in the guide's section 6.11. A step added with a side effect fails here until it carries all three.
public sealed class SaveHookRationaleArchitectureTests
{
    // Markers and the steps that only refuse: they change nothing, so they carry no rationale.
    private static readonly string[] NoSideEffect =
        ["ChangeDetection", "AppendOnlyGuard", "TenantWriteGuard", "IntegrationJobMetadataCheck", "OrderBuyerTypeCheck", "OrderCustomerSearchNameCheck", "EntityFrameworkWrite"];

    private static readonly string TestsFolder = Path.Combine(TestRepository.Root(), "tests", "MarketplaceHub.Application.Tests");

    [Fact]
    public void Every_step_with_a_side_effect_says_why_it_stays_and_names_the_test_that_pins_it()
    {
        var expected = SaveHooks.Pipeline.Select(x => x.Name).Where(x => !NoSideEffect.Contains(x, StringComparer.Ordinal)).ToList();
        Assert.Equal(expected, SaveHooks.KeptInSave.Select(x => x.Step));
        var assembly = typeof(SaveHookRationaleArchitectureTests).Assembly;
        Assert.All(SaveHooks.KeptInSave, rationale =>
        {
            Assert.False(string.IsNullOrWhiteSpace(rationale.KeptBecause), $"{rationale.Step} does not say why it stays in the save");
            var parts = rationale.PinnedBy.Split('.');
            Assert.True(parts.Length == 2, $"{rationale.Step}: PinnedBy is Type.Method, not {rationale.PinnedBy}");
            var type = assembly.GetTypes().SingleOrDefault(x => x.Name == parts[0]);
            Assert.True(type is not null, $"{rationale.Step}: test class {parts[0]} not found");
            Assert.True(type!.GetMethod(parts[1], BindingFlags.Public | BindingFlags.Instance) is not null, $"{rationale.Step}: test {rationale.PinnedBy} not found");
        });
    }

    // Every timed step is asserted by its name in a real save's trace (db.SaveHookTrace); the two untimed bookkeeping steps are pinned by
    // their test above (a savepoint rolled back, a transaction ended without its commit).
    [Fact]
    public void Every_timed_step_is_asserted_by_name_in_a_save_trace()
    {
        var traced = Directory.EnumerateFiles(TestsFolder, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}ArchitectureTests{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(File.ReadAllText)
            .Where(code => code.Contains("SaveHookTrace", StringComparison.Ordinal))
            .ToList();
        var missing = SaveHooks.Pipeline.Where(x => x.Timed && !traced.Any(code => code.Contains($"\"{x.Name}\"", StringComparison.Ordinal))).Select(x => x.Name).ToList();
        Assert.True(missing.Count == 0, $"No save trace asserts these steps by name: {string.Join(", ", missing)}");
        Assert.All(SaveHooks.Pipeline.Where(x => !x.Timed), step => Assert.Contains(SaveHooks.KeptInSave, x => x.Step == step.Name));
    }

    // The guide's closing table (section 6.11) names each kept step with the test that pins it.
    [Fact]
    public void The_guide_names_each_kept_step_with_its_test()
    {
        var guide = GuideDocument.Section("6.11");
        var missing = SaveHooks.KeptInSave.Where(x => !guide.Contains($"| `{x.Step}` |", StringComparison.Ordinal)
            || !guide.Contains($"`{x.PinnedBy}`", StringComparison.Ordinal)).Select(x => x.Step).ToList();
        Assert.True(missing.Count == 0, $"{GuideDocument.PartOf("6.11")} (section 6.11) misses the row or the test of: {string.Join(", ", missing)}");
    }
}
