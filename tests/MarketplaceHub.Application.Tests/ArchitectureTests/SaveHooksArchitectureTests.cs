using System.Diagnostics.Metrics;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Telemetry;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// ARC-002 (audit 6 Dec 2026, big job 7 phase F0): the hidden steps of AppDbContext.SaveChangesAsync are one named, ordered list
// (SaveHooks.Pipeline). This pins it: the list itself (a literal here, so a step added, removed or moved fails until this
// file and the table in docs/ISLEYIS-KILAVUZU.md (section 6.11, docs/kilavuz/) are changed with it), the method (it calls exactly those steps, in that
// order), the entity types the list says trigger them (the same types HookedTableBulkWriteArchitectureTests derives from the
// hooks' source: a hook that starts reading a new type fails here until it is named), and the guide's table.
public sealed class SaveHooksArchitectureTests
{
    private const string Context = "src/MarketplaceHub.Infrastructure/Persistence/AppDbContext.cs";

    // The order a save runs its steps in (SaveHooks.Pipeline), then the commit-time steps. Changing it changes what a save does:
    // the reasons for the order stand beside the list in SaveHooks.
    private static readonly string[] Expected =
    [
        "ChangeDetection", "AppendOnlyGuard", "TenantWriteGuard", "IntegrationJobMetadataCheck", "OrderBuyerTypeCheck", "OrderCustomerSearchNameCheck", "ReaddressedOfferMarksCheck", "SyncCursorProgress",
        "DataChangeOutbox", "ReturnCardColumnsBefore", "ProductModelLinkCapture", "CatalogListGenerationBump",
        "InvoiceProblemCapture", "ProductModelLock", "ProductModelGiveNewCards", "EntityFrameworkWrite", "CatalogListGenerationBumpAfter",
        "ReturnCardColumnsAfter", "ProductModelLinkAfterSave", "ProductModelSettleFresh", "DeferredModelValuesRefresh",
        "InvoiceProblemRecord", "GivenModelFieldsForget", "ProductModelFreshForget", "ModelMirrorReportForget",
        "CommitDeferredModelValuesRefresh", "CommitInvoiceProblemFlush", "InvoiceProblemSavepoints", "InvoiceProblemDrop",
    ];

    private static string ContextCode() => ArchitectureSource.Files("src").Single(x => x.File == Context).Code;

    private static string SaveChangesBody(string code)
    {
        var start = code.IndexOf("public override async Task<int> SaveChangesAsync(", StringComparison.Ordinal);
        Assert.True(start >= 0, "AppDbContext.SaveChangesAsync was renamed: point SaveHooksArchitectureTests at it.");
        return code[start..(ArchitectureSource.Closing(code, code.IndexOf('{', start)) + 1)];
    }

    [Fact]
    public void The_pipeline_is_the_pinned_inventory()
    {
        Assert.Equal(Expected, SaveHooks.Pipeline.Select(x => x.Name).ToArray());
        Assert.Equal(SaveHooks.Pipeline.Count, SaveHooks.Pipeline.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count());
        // The phases only move forward: the list is the execution order.
        var phases = SaveHooks.Pipeline.Select(x => x.Phase).ToList();
        Assert.Equal(phases.Order().ToList(), phases);
        Assert.All(SaveHooks.Pipeline, step =>
        {
            Assert.False(string.IsNullOrWhiteSpace(step.Source), $"{step.Name} names no source");
            Assert.False(string.IsNullOrWhiteSpace(step.SideEffect), $"{step.Name} names no side effect");
            Assert.False(string.IsNullOrWhiteSpace(step.Condition), $"{step.Name} names no condition");
        });
    }

    [Fact]
    public void The_order_dependencies_hold()
    {
        int At(string step) => Array.IndexOf(Expected, step);
        // A guard that throws runs before any step that adds or changes something: it leaves nothing behind in the tracker.
        // The changes are detected once before the checks, which read that result without detecting again.
        Assert.Equal(0, At("ChangeDetection"));
        Assert.Equal(1, At("AppendOnlyGuard"));
        Assert.Equal(2, At("TenantWriteGuard"));
        Assert.Equal(3, At("IntegrationJobMetadataCheck"));
        Assert.Equal(4, At("OrderBuyerTypeCheck"));
        Assert.Equal(5, At("OrderCustomerSearchNameCheck"));
        // The card columns a save writes onto a return claim raise no outbox event of their own.
        Assert.True(At("DataChangeOutbox") < At("ReturnCardColumnsBefore"));
        // Original values are gone after the write.
        Assert.True(At("ProductModelLinkCapture") < At("EntityFrameworkWrite"));
        Assert.True(At("InvoiceProblemCapture") < At("EntityFrameworkWrite"));
        // The model rows are locked before a card row is written, and a new card is given its model before its insert.
        Assert.True(At("ProductModelLock") < At("ProductModelGiveNewCards") && At("ProductModelGiveNewCards") < At("EntityFrameworkWrite"));
        // The product list's counters move before and after the write.
        Assert.True(At("CatalogListGenerationBump") < At("EntityFrameworkWrite") && At("EntityFrameworkWrite") < At("CatalogListGenerationBumpAfter"));
        // The links are written after the rows they link.
        Assert.True(At("EntityFrameworkWrite") < At("ProductModelLinkAfterSave") && At("ProductModelLinkAfterSave") < At("ProductModelSettleFresh"));
    }

    [Fact]
    public void SaveChangesAsync_calls_the_steps_of_the_pipeline_in_its_order()
    {
        var body = SaveChangesBody(ContextCode());
        var called = System.Text.RegularExpressions.Regex.Matches(body, @"SaveHooks\.Time\(SaveHooks\.(?<step>\w+),").Select(x => x.Groups["step"].Value).ToList();
        Assert.True(called.SequenceEqual(SaveHooks.SaveSteps.Where(x => x.Timed).Select(x => x.Name), StringComparer.Ordinal),
            $"SaveChangesAsync calls: {string.Join(", ", called)}\nSaveHooks.Pipeline (save steps): {string.Join(", ", SaveHooks.SaveSteps.Select(x => x.Name))}\n"
            + "Add, remove or move the step in both (and in the test and the guide's table); a step is a hidden side effect of every save.");
    }

    [Fact]
    public void The_commit_steps_run_in_both_commits_of_the_transaction()
    {
        var code = ContextCode();
        foreach (var step in SaveHooks.Pipeline.Where(x => x.Phase == SaveHookPhase.OnCommit))
        {
            var count = System.Text.RegularExpressions.Regex.Matches(code, $@"SaveHooks\.Time\(SaveHooks\.{step.Name},").Count;
            Assert.Equal(step.Timed ? 2 : 0, count);
        }
    }

    [Fact]
    public void The_triggers_of_the_pipeline_are_the_types_the_hooks_read()
    {
        var files = ArchitectureSource.Files("src").ToDictionary(x => x.File, x => x.Code, StringComparer.Ordinal);
        var read = HookedTableBulkWriteArchitectureTests.HookedTypes(files).Types;
        var named = SaveHooks.Pipeline.SelectMany(x => x.Triggers).Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        Assert.True(read.SetEquals(named),
            $"Read by a hook but not named in SaveHooks.Pipeline: {string.Join(", ", read.Except(named).Order(StringComparer.Ordinal))}\n"
            + $"Named but no hook reads it: {string.Join(", ", named.Except(read).Order(StringComparer.Ordinal))}");
    }

    [Fact]
    public void The_outbox_step_names_every_type_the_outbox_announces()
    {
        // IntegrationOutboxEvent is read (the events already added are not announced twice), not announced.
        var outbox = SaveHooks.Pipeline.Single(x => x.Name == "DataChangeOutbox").Triggers.Select(x => x.Name).Where(x => x != "IntegrationOutboxEvent").ToHashSet(StringComparer.Ordinal);
        var code = ContextCode();
        var start = code.IndexOf("OutboxChange(object entity)", StringComparison.Ordinal);
        var body = code[start..(ArchitectureSource.Closing(code, code.IndexOf('{', start)) + 1)];
        var arms = System.Text.RegularExpressions.Regex.Matches(body, @"\b(?<type>[A-Z]\w+) value =>").Select(x => x.Groups["type"].Value).ToHashSet(StringComparer.Ordinal);
        Assert.True(arms.SetEquals(outbox), $"OutboxChange has {string.Join(", ", arms.Order(StringComparer.Ordinal))}; the step names {string.Join(", ", outbox.Order(StringComparer.Ordinal))}");
    }

    [Fact]
    public void The_guide_has_a_row_for_every_step()
    {
        // The table stands in section 6.11 (Kayıt kancaları) of the guide, whichever chapter file holds it.
        var guide = GuideDocument.Section("6.11");
        var missing = SaveHooks.Pipeline.Where(x => !guide.Contains($"| `{x.Name}` |", StringComparison.Ordinal)).Select(x => x.Name).ToList();
        Assert.True(missing.Count == 0, $"{GuideDocument.PartOf("6.11")} (section 6.11) has no row (| `Step` |) for: {string.Join(", ", missing)}");
    }

    // The timing: one histogram, one tag, the step's name; no listener, no cost.
    [Fact]
    public void A_step_is_timed_and_traced()
    {
        const string step = "SaveHooksArchitectureTests-step";
        var recorded = new List<string?>();
        var duration = MarketplaceHubTelemetry.SaveHookDuration;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (ReferenceEquals(instrument, duration)) meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((_, measurement, tags, _) =>
        {
            Assert.True(measurement >= 0);
            lock (recorded) recorded.Add(tags.ToArray().Where(x => x.Key == "hook").Select(x => x.Value as string).SingleOrDefault());
        });
        listener.Start();
        var trace = new List<string>();
        using (new SaveHookTiming(step, trace)) { }
        Assert.Equal([step], trace);
        lock (recorded) Assert.Equal(1, recorded.Count(x => x == step));
    }
}
