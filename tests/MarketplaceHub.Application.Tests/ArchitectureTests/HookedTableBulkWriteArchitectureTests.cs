using System.Reflection;
using System.Text.RegularExpressions;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// O7 / ARC-019 (audit 6 Dec 2026): ExecuteUpdate and ExecuteDelete go straight to the database, past AppDbContext's
// SaveChanges hooks (the change outbox the reports and screens follow, the append-only guards, the cursor progress, the
// re-addressed offer marks, the model links, the buyer type and search name, the return card columns). A new bulk write
// on a table a hook watches is refused; the ones that exist are listed and the list may only shrink.
public sealed partial class HookedTableBulkWriteArchitectureTests
{
    private const string Context = "src/MarketplaceHub.Infrastructure/Persistence/AppDbContext.cs";

    [GeneratedRegex(@"\b(?<type>[A-Z]\w+) value =>", RegexOptions.CultureInvariant)]
    private static partial Regex OutboxArm();

    [GeneratedRegex(@"\bEntries<(?<type>[A-Z]\w+)>", RegexOptions.CultureInvariant)]
    private static partial Regex TrackedEntries();

    [GeneratedRegex(@"\b(?<helper>[A-Z]\w+)\.\w+\(\s*(?:this|ChangeTracker)\b", RegexOptions.CultureInvariant)]
    private static partial Regex HookHelperCall();

    [GeneratedRegex(@"\.Execute(?<kind>Update|Delete)(?:Async)?\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex BulkWrite();

    [GeneratedRegex(@"\.(?<set>[A-Z]\w+)\b(?!\s*\()", RegexOptions.CultureInvariant)]
    private static partial Regex MemberAccess();

    // The entity types a SaveChanges hook of AppDbContext reads from the change tracker: the outbox events of
    // AppendDataChangeOutboxEvents (OutboxChange), the append-only guards and the other Entries<T> of AppDbContext, and the
    // Entries<T> of every helper SaveChanges hands its tracker or itself to (OrderBuyerTypes, ReturnCardColumns, …).
    internal static HashSet<string> HookedTypes(IReadOnlyDictionary<string, string> files)
    {
        var context = files[Context];
        var outbox = context[context.IndexOf("OutboxChange(object entity)", StringComparison.Ordinal)..];
        outbox = outbox[..outbox.IndexOf("};", StringComparison.Ordinal)];
        var types = OutboxArm().Matches(outbox).Select(x => x.Groups["type"].Value).ToHashSet(StringComparer.Ordinal);
        types.UnionWith(TrackedEntries().Matches(context).Select(x => x.Groups["type"].Value));
        foreach (var helper in HookHelperCall().Matches(context).Select(x => x.Groups["helper"].Value).Distinct())
            foreach (var (_, code) in files.Where(x => Regex.IsMatch(x.Value, $@"\bclass {helper}\b")))
                types.UnionWith(TrackedEntries().Matches(code).Select(x => x.Groups["type"].Value));
        return types;
    }

    // DbSet property name → entity type name, from AppDbContext itself.
    internal static Dictionary<string, string> DbSets() =>
        typeof(AppDbContext).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(x => x.PropertyType.IsGenericType && x.PropertyType.GetGenericTypeDefinition() == typeof(DbSet<>))
            .ToDictionary(x => x.Name, x => x.PropertyType.GetGenericArguments()[0].Name, StringComparer.Ordinal);

    [GeneratedRegex(@"(?<![\w.])(?<root>[A-Za-z_]\w*)\s*(?:\([^;{}()\n]*\)\s*)?\??\.\s*(?:Where|AsQueryable|ExecuteUpdate|ExecuteDelete|Take|OrderBy|IgnoreQueryFilters|TagWith)\w*\b", RegexOptions.CultureInvariant)]
    private static partial Regex QueryRoot();

    // Every ExecuteUpdate/ExecuteDelete with the entity type it writes: the first DbSet its statement names, else the
    // IQueryable<T> its query variable, parameter or method is declared as, or the DbSet that variable starts from
    // ("?" when none of these says).
    internal static List<(int Line, string Kind, string Entity)> BulkWrites(string code, IReadOnlyDictionary<string, string> sets)
    {
        var found = new List<(int, string, string)>();
        foreach (Match call in BulkWrite().Matches(code))
        {
            var start = code.LastIndexOf(';', call.Index) + 1;
            var statement = code[start..(call.Index + call.Length)];
            found.Add((ArchitectureSource.LineOf(code, call.Index), call.Groups["kind"].Value, Entity(statement, code[..call.Index], code, sets) ?? "?"));
        }
        return found;
    }

    private static string? Entity(string statement, string before, string file, IReadOnlyDictionary<string, string> sets, int depth = 0)
    {
        if (MemberAccess().Matches(statement).Select(x => x.Groups["set"].Value).FirstOrDefault(sets.ContainsKey) is { } set) return sets[set];
        if (depth > 3) return null;
        var roots = QueryRoot().Matches(statement).Select(x => x.Groups["root"].Value)
            .Concat(Regex.Matches(statement, @"(?<![\w.])(?<call>[A-Z]\w*)\s*\(").Select(x => x.Groups["call"].Value));
        foreach (var root in roots.Distinct())
        {
            // IQueryable<T> root (a parameter) or IQueryable<T> Root( (a method), nearest declaration first.
            var declared = Regex.Matches(before, $@"IQueryable<(?<type>[A-Z]\w*)>\??\s+{Regex.Escape(root)}\b").LastOrDefault()
                ?? Regex.Matches(file, $@"IQueryable<(?<type>[A-Z]\w*)>\??\s+{Regex.Escape(root)}\s*\(").FirstOrDefault();
            if (declared is not null) return declared.Groups["type"].Value;
            // var root = <a query>; the query's own DbSet, variable or parameter.
            var assigned = Regex.Matches(before, $@"\b(?:var|IQueryable<\w+>)\s+{Regex.Escape(root)}\s*=(?<init>[^;]*)").LastOrDefault();
            if (assigned is not null && Entity(assigned.Groups["init"].Value, before[..assigned.Index], file, sets, depth + 1) is { } entity) return entity;
        }
        return null;
    }

    // Hooks that only look at rows the save adds (a job's metadata, the outbox's own duplicates): a bulk update or delete
    // adds no row, so it misses nothing there.
    private static readonly HashSet<string> AddedRowsOnly = new(StringComparer.Ordinal) { "IntegrationJob", "IntegrationOutboxEvent" };

    // The bulk writes on hooked tables that exist on 7 Dec 2026, by file and entity. Each was written knowing the hook
    // (most say so where they stand): the hooks' own backfills (OrderBuyerTypes, OrderCustomerSearchNames,
    // ReturnCardColumns, ModelMirror, ProductModelLinks), columns no hook reads (a link's health and last-seen times, a
    // telemetry time, a pause or partial-send state kept in a cursor row), and deletes that announce themselves
    // (CancelledReturnClaimCleanup). A new one goes through the tracker and SaveChanges, or is reviewed and listed here.
    private static readonly Dictionary<string, int> Allowed = new(StringComparer.Ordinal)
    {
        ["src/MarketplaceHub.Api/Catalog/CatalogEndpoints.ProductMediaWrites.cs|ProductMedia"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/CancelledReturnClaimCleanup.cs|ReturnClaim"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/CancelledReturnClaimCleanup.cs|ReturnDecision"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/CancelledReturnClaimCleanup.cs|ReturnLine"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoicingJobProcessor.cs|Invoice"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/InvoiceReconciliationService.cs|Order"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/InvoiceReconciliationService.cs|ShipmentPackage"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/ListingVerificationService.cs|MarketplaceVariantLink"] = 5,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/MarketplaceJobProcessor.Telemetry.cs|PlatformConnection"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/PriceStockService.PttAvmPartialVariants.cs|SyncCursor"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/PriceStockService.cs|MarketplaceVariantLink"] = 3,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/ReactivationCatchUpNotice.cs|SyncCursor"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/VariantLinkBookkeeping.cs|MarketplaceVariantLink"] = 5,
        ["src/MarketplaceHub.Infrastructure/Persistence/ModelMirror.cs|Product"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/OrderBuyerTypes.cs|Order"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OrderCustomerSearchNames.cs|Order"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductModelLinks.cs|Product"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductModelLinks.cs|ProductVariant"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReturnCardColumns.cs|ReturnClaim"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ShipmentService.ShipmentActions.cs|Order"] = 1,
    };

    internal static Dictionary<string, int> HookedBulkWrites(IReadOnlyDictionary<string, string> files, HashSet<string> hooked, IReadOnlyDictionary<string, string> sets)
    {
        var found = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (file, code) in files)
            foreach (var (_, _, entity) in BulkWrites(code, sets))
                // A write whose table the scan cannot tell is refused too: name the query's type (IQueryable<T>) or its DbSet.
                if (entity == "?" || hooked.Contains(entity) && !AddedRowsOnly.Contains(entity))
                    found[$"{file}|{entity}"] = found.GetValueOrDefault($"{file}|{entity}") + 1;
        return found;
    }

    [Fact]
    public void No_new_bulk_write_on_a_table_a_SaveChanges_hook_watches()
    {
        var files = ArchitectureSource.Files("src").ToDictionary(x => x.File, x => x.Code, StringComparer.Ordinal);
        var found = HookedBulkWrites(files, HookedTypes(files), DbSets());
        var (grown, shrunk) = ApiDbContextArchitectureTests.Compare(found, Allowed);
        Assert.True(grown.Count == 0, "ExecuteUpdate/ExecuteDelete skips AppDbContext's SaveChanges hooks: change these rows through the tracker and " +
            "SaveChanges, or review the hook and list the write (file|entity):\n" + string.Join("\n", grown));
        Assert.True(shrunk.Count == 0, "Fewer bulk writes than listed: lower the list to what is left (it may only shrink):\n" + string.Join("\n", shrunk));
    }

    [Fact]
    public void The_hooked_tables_are_read_from_the_hooks_themselves()
    {
        var files = ArchitectureSource.Files("src").ToDictionary(x => x.File, x => x.Code, StringComparer.Ordinal);
        var hooked = HookedTypes(files);
        // The outbox (OutboxChange), an append-only guard, the cursor progress, and a helper's Entries<T> (ChannelOfferSendMarks, ReturnCardColumns).
        foreach (var type in new[] { "Order", "StockLedgerEntry", "PlatformConnection", "AuditLog", "InvoiceLine", "SyncCursor", "MarketplaceVariantLink", "ReturnDecision" })
            Assert.Contains(type, hooked);
        Assert.DoesNotContain("PriceStockSendLog", hooked);
    }

    [Theory]
    // A DbSet named in the statement.
    [InlineData("await db.Orders.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Note, note), ct);", "Order")]
    [InlineData("await db.PriceStockSendLogs.Where(x => x.At < cut).ExecuteDeleteAsync(ct);", "PriceStockSendLog")]
    // A query held in a variable, a parameter or returned by a method.
    [InlineData("var rows = db.ShipmentPackages.Where(x => x.Id == id);\nif (go) await rows.ExecuteDeleteAsync(ct);", "ShipmentPackage")]
    [InlineData("Task M(IQueryable<ReturnLine> lines) => lines.ExecuteDeleteAsync(ct);", "ReturnLine")]
    [InlineData("IQueryable<Invoice> Open() => null!;\nvar q = Open();\nawait q.Where(x => x.A).ExecuteUpdateAsync(s => s, ct);", "Invoice")]
    [InlineData("await something.ExecuteDeleteAsync(ct);", "?")]
    public void The_scanner_finds_the_table_of_a_bulk_write(string source, string entity)
    {
        var sets = new Dictionary<string, string>(StringComparer.Ordinal) { ["Orders"] = "Order", ["PriceStockSendLogs"] = "PriceStockSendLog", ["ShipmentPackages"] = "ShipmentPackage" };
        Assert.Equal(entity, Assert.Single(BulkWrites(ArchitectureSource.Code(source), sets)).Entity);
    }

    [Fact]
    public void A_new_bulk_write_on_a_hooked_table_is_refused()
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["src/MarketplaceHub.Infrastructure/Persistence/NewService.cs"] = ArchitectureSource.Code("await db.Orders.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, \"X\"), ct);\nawait db.IntegrationJobs.ExecuteDeleteAsync(ct);\nawait db.PriceStockSendLogs.ExecuteDeleteAsync(ct);"),
        };
        var sets = new Dictionary<string, string>(StringComparer.Ordinal) { ["Orders"] = "Order", ["IntegrationJobs"] = "IntegrationJob", ["PriceStockSendLogs"] = "PriceStockSendLog" };
        var found = HookedBulkWrites(files, ["Order", "IntegrationJob"], sets);
        Assert.Equal(["src/MarketplaceHub.Infrastructure/Persistence/NewService.cs|Order"], found.Keys);
        Assert.Single(ApiDbContextArchitectureTests.Compare(found, Allowed).Grown);
    }
}
