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
        "src/MarketplaceHub.Infrastructure/Persistence/InvoicingJobProcessor.cs",
        Ingestion,
        Seam,
    ];

    [GeneratedRegex(@"(?:Customer|ShipmentAddress|InvoiceAddress)SnapshotJson\s*=[^=>]")]
    private static partial Regex SnapshotAssignment();

    [GeneratedRegex(@"\bnew\s+Order\b(?!\w)")]
    private static partial Regex NewOrder();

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
