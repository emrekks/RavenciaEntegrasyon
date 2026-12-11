using MarketplaceHub.Infrastructure.Persistence;
using Xunit;
using Xunit.Abstractions;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// ARC-002 closing work (phase A): the bulk writes and raw SQL writes that skip AppDbContext's SaveChanges steps
// (HookedTableBulkWriteArchitectureTests.Allowed counts them and only lets the count fall; the ceilings below are the
// numbers, so no document repeats them) each belong to a file that
// HookBypassInventory describes: the symbols, why skipping is safe, and what repairs the work of the skipped steps. The steps a
// bypass skips are derived here from the pipeline (the steps whose triggers name the table's entity), never written by hand.
public sealed class HookBypassInventoryArchitectureTests(ITestOutputHelper output)
{
    // The ceilings equal today's real numbers (11 Dec 2026: 115 skips in 95 keys over 27 files) and only fall: a branch that
    // removes a bypass lowers its constant (the test prints that it fell and never fails for it, so it cannot break a merge).
    private const int MaxSkips = 115;
    private const int MaxKeys = 95;
    private const int MaxFiles = 27;

    private static IEnumerable<(string File, string Entity, int Count)> Baseline() =>
        HookedTableBulkWriteArchitectureTests.Allowed.Select(x => (File: x.Key[..x.Key.IndexOf('|', StringComparison.Ordinal)], Entity: x.Key[(x.Key.IndexOf('|', StringComparison.Ordinal) + 1)..], Count: x.Value));

    [Fact]
    public void Every_file_of_the_baseline_has_one_entry_and_every_entry_a_file_of_the_baseline()
    {
        var baselineFiles = Baseline().Select(x => x.File).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var entryFiles = HookBypassInventory.All.Select(x => x.File).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(baselineFiles, entryFiles);
    }

    [Fact]
    public void Every_entry_names_symbols_the_file_has_and_gives_a_reason_and_a_repair()
    {
        var root = TestRepository.Root();
        foreach (var entry in HookBypassInventory.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.Why), $"{entry.File}: no reason");
            Assert.False(string.IsNullOrWhiteSpace(entry.Repair), $"{entry.File}: no repair");
            Assert.NotEmpty(entry.Symbols);
            var code = File.ReadAllText(Path.Combine(root, entry.File));
            foreach (var symbol in entry.Symbols)
                Assert.True(code.Contains(symbol, StringComparison.Ordinal), $"{entry.File} has no symbol {symbol}: the entry is stale");
        }
    }

    [Fact]
    public void Every_bypass_skips_at_least_one_step_and_the_counts_only_fall()
    {
        var tables = HookedTableBulkWriteArchitectureTests.Tables();
        var steps = SaveHooks.Pipeline.Where(x => x.Triggers.Length > 0).ToList();
        var unhooked = new List<string>();
        foreach (var (file, entity, _) in Baseline())
        {
            var name = entity.Contains('.', StringComparison.Ordinal) ? tables.GetValueOrDefault(entity) : entity;
            if (name is null || !steps.Any(step => step.Triggers.Any(type => type.Name == name))) unhooked.Add($"{file}|{entity}");
        }
        Assert.True(unhooked.Count == 0, $"A bypass of an entity no step triggers on is no bypass; remove it from the baseline: {string.Join(", ", unhooked)}");
        var skips = HookedTableBulkWriteArchitectureTests.Allowed.Values.Sum();
        var keys = HookedTableBulkWriteArchitectureTests.Allowed.Count;
        var files = Baseline().Select(x => x.File).Distinct(StringComparer.Ordinal).Count();
        Assert.True(skips <= MaxSkips, $"The count of bypasses grew ({skips} > {MaxSkips}).");
        Assert.True(keys <= MaxKeys, $"The number of bypass keys grew ({keys} > {MaxKeys}).");
        Assert.True(files <= MaxFiles, $"The number of files with a bypass grew ({files} > {MaxFiles}).");
        if (skips < MaxSkips) output.WriteLine($"Fell: lower MaxSkips to {skips}.");
        if (keys < MaxKeys) output.WriteLine($"Fell: lower MaxKeys to {keys}.");
        if (files < MaxFiles) output.WriteLine($"Fell: lower MaxFiles to {files}.");
    }
}
