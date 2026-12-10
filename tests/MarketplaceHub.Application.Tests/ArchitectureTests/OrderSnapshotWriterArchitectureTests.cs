using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// ARC-002 (big job 7, F3/F4): an order's derived columns (BuyerType, the customer search name) follow its snapshots where the snapshots
// are written, through OrderSnapshots; AppDbContext only checks them. So no other code may assign a snapshot of an order, and the one
// place that builds a new order must derive its columns. The files below are the only ones that name `…SnapshotJson = …` in src:
// the seam itself, the new order's initializer (followed by OrderSnapshots.Derive), a record copy of a remote order (a DTO, no order row)
// and an anonymous object of the invoice payload. A new writer of a tracked order must call OrderSnapshots.Write instead.
public sealed partial class OrderSnapshotWriterArchitectureTests
{
    private const string Seam = "src/MarketplaceHub.Infrastructure/Persistence/OrderSnapshots.cs";
    private const string Ingestion = "src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/OrderIngestionService.OrderIngestion.cs";

    private static readonly string[] Allowed =
    [
        "src/MarketplaceHub.Infrastructure/Adapters/Hepsiburada/HepsiburadaJsonMapper.Returns.cs",
        "src/MarketplaceHub.Infrastructure/Persistence/InvoicingJobProcessor.Submit.cs",
        Ingestion,
        Seam,
    ];

    [GeneratedRegex(@"(?:Customer|ShipmentAddress|InvoiceAddress)SnapshotJson\s*=[^=>]")]
    private static partial Regex SnapshotAssignment();

    [GeneratedRegex(@"\bnew\s+Order\b(?!\w)")]
    private static partial Regex NewOrder();

    // The other ways to write a snapshot column without the `Snapshot = value` assignment: a bulk update (SetProperty), the change
    // tracker's property entry (CurrentValue / IsModified assigned), a null-coalescing assignment, a raw SQL assignment of the column.
    [GeneratedRegex(@"SetProperty\(\s*\w+\s*=>\s*\w+\.(?:Customer|ShipmentAddress|InvoiceAddress)SnapshotJson\b"
        + @"|\.Property\(\s*(?:nameof\(\s*\w+\.(?:Customer|ShipmentAddress|InvoiceAddress)SnapshotJson\s*\)|""(?:Customer|ShipmentAddress|InvoiceAddress)SnapshotJson""|\w+\s*=>\s*\w+\.(?:Customer|ShipmentAddress|InvoiceAddress)SnapshotJson)\s*\)\s*\.(?:CurrentValue|IsModified)\s*="
        + @"|(?:Customer|ShipmentAddress|InvoiceAddress)SnapshotJson\s*\?\?="
        + @"|""(?:Customer|ShipmentAddress|InvoiceAddress)SnapshotJson""\s*=[^=]")]
    private static partial Regex OtherSnapshotWrite();

    // The one writer outside the change tracker: the Trendyol invoice check updates the snapshots, the buyer type, the search name and its
    // stamp in one ExecuteUpdate (OrderSnapshotWritersTests pins that it writes the name).
    private static readonly string[] AllowedOtherWriters = ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/InvoiceReconciliationService.cs"];

    private static List<(string File, string Code)> Sources()
    {
        var root = TestRepository.Root();
        return [.. Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(path => (File: Path.GetRelativePath(root, path).Replace('\\', '/'), Code: File.ReadAllText(path)))];
    }

    [Fact]
    public void No_other_way_of_writing_a_snapshot_column_exists_outside_the_invoice_checks_bulk_update()
    {
        var writers = Sources().Where(x => OtherSnapshotWrite().IsMatch(x.Code)).Select(x => x.File).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(AllowedOtherWriters, writers);
    }

    // The patterns above, on invented lines: each shape is caught.
    [Theory]
    [InlineData("db.Orders.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.CustomerSnapshotJson, json));", true)]
    [InlineData("entry.Property(x => x.InvoiceAddressSnapshotJson).CurrentValue = json;", true)]
    [InlineData("entry.Property(\"ShipmentAddressSnapshotJson\").CurrentValue = json;", true)]
    [InlineData("entry.Property(nameof(Order.CustomerSnapshotJson)).IsModified = true;", true)]
    [InlineData("order.CustomerSnapshotJson ??= json;", true)]
    [InlineData("UPDATE sales.orders SET \"InvoiceAddressSnapshotJson\" = @v", true)]
    [InlineData("var column = entry.Property(nameof(Order.CustomerSnapshotJson)).IsModified;", false)]
    [InlineData("var json = order.CustomerSnapshotJson;", false)]
    public void The_patterns_catch_each_shape(string line, bool caught) => Assert.Equal(caught, OtherSnapshotWrite().IsMatch(line));

    [Fact]
    public void Only_the_seam_and_the_new_order_initializer_assign_a_snapshot_of_an_order()
    {
        var root = TestRepository.Root();
        var sources = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(path => (File: Path.GetRelativePath(root, path).Replace('\\', '/'), Code: File.ReadAllText(path)))
            .ToList();

        var writers = sources.Where(x => SnapshotAssignment().IsMatch(x.Code)).Select(x => x.File).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(Allowed.Order(StringComparer.Ordinal), writers);

        // The one place that builds an order derives its columns before the order is added.
        var builders = sources.Where(x => NewOrder().IsMatch(x.Code)).Select(x => x.File).ToList();
        Assert.Equal([Ingestion], builders);
        Assert.Contains("OrderSnapshots.Derive(order);", sources.Single(x => x.File == Ingestion).Code, StringComparison.Ordinal);
    }
}
