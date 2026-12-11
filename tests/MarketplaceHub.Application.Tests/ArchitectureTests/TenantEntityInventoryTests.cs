using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// ARC-011, F0 (10 Dec 2026): every entity of the model is listed with what it says about tenants, and the list is pinned in
// TenantEntityInventory.txt. A new entity (or one that gains or loses its TenantId) does not pass until it is in the inventory:
// the person adding it decides, in the same change, whether a tenant filter has to cover it (kind "tenant"), or why it stands
// outside one (kind "global": identity, rate limits, reference data; kind "tenant-nullable": a row that may belong to no tenant yet).
// The inventory is what the tenant filter shadow (TenantFilterShadow) and, later, the global query filter are judged against.
//   Name|schema.table|kind|reason      (the reason is required for every kind but "tenant")
public sealed class TenantEntityInventoryTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly string[] Kinds = ["tenant", "tenant-nullable", "global"];

    internal sealed record Row(string Name, string Table, string Kind, string Reason);

    private static string InventoryPath() => Path.Combine(TestRepository.Root(), "tests", "MarketplaceHub.Application.Tests", "TenantEntityInventory.txt");

    internal static List<(string Name, string Table, string Kind)> Current()
    {
        using var db = DashboardOrderVisibilityTests.MetadataOnlyContext();
        return [.. db.Model.GetEntityTypes()
            .Where(entity => !entity.IsOwned())
            .Select(entity =>
            {
                var tenantId = entity.FindProperty("TenantId");
                var kind = tenantId is null ? "global" : tenantId.IsNullable ? "tenant-nullable" : "tenant";
                var table = entity.GetTableName() is { } name ? $"{entity.GetSchema() ?? "public"}.{name}" : "(no table)";
                return (Name: entity.ClrType.Name, Table: table, Kind: kind);
            })
            .OrderBy(x => x.Name, StringComparer.Ordinal)];
    }

    internal static List<Row> Pinned() => [.. File.ReadAllLines(InventoryPath())
        .Select(line => line.Trim())
        .Where(line => line.Length > 0 && !line.StartsWith('#'))
        .Select(line => line.Split('|'))
        .Select(parts => new Row(parts[0], parts[1], parts[2], parts.Length > 3 ? parts[3] : ""))];

    [Fact]
    public void Every_entity_of_the_model_is_in_the_tenant_inventory_with_its_kind()
    {
        var current = Current().Select(x => $"{x.Name}|{x.Table}|{x.Kind}").ToHashSet(StringComparer.Ordinal);
        var pinned = Pinned().Select(x => $"{x.Name}|{x.Table}|{x.Kind}").ToHashSet(StringComparer.Ordinal);
        var missing = current.Except(pinned).Order(StringComparer.Ordinal).ToList();
        var stale = pinned.Except(current).Order(StringComparer.Ordinal).ToList();
        output.WriteLine($"{current.Count} entities in the model, {Pinned().Count(x => x.Kind == "tenant")} of them tenant entities.");
        Assert.True(missing.Count == 0 && stale.Count == 0,
            "TenantEntityInventory.txt does not match the model (ARC-011).\nIn the model, not in the inventory (add each with its kind; a kind other than \"tenant\" needs a reason):\n    "
            + string.Join("\n    ", missing) + "\nIn the inventory, not in the model (remove or correct):\n    " + string.Join("\n    ", stale));
    }

    [Fact]
    public void An_entity_outside_the_tenant_filter_says_why_and_the_kinds_are_known()
    {
        var rows = Pinned();
        Assert.All(rows, row => Assert.Contains(row.Kind, Kinds));
        var unexplained = rows.Where(row => row.Kind != "tenant" && string.IsNullOrWhiteSpace(row.Reason)).Select(row => row.Name).ToList();
        Assert.True(unexplained.Count == 0, "These entities stand outside a tenant filter without a reason: " + string.Join(", ", unexplained));
        Assert.Equal(rows.Count, rows.Select(row => row.Name).Distinct(StringComparer.Ordinal).Count());
    }
}
