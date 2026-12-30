using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Xunit.Abstractions;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// O7 / ARC-019 and ARC-002 / COD-001 (audit 6 Dec 2026, roadmap O2): AppDbContext.SaveChangesAsync runs hooks on the rows it
// saves (the change outbox the reports and screens follow, the append-only guards, the cursor progress, the re-addressed
// offer marks, the model links and the product list's rule-check generation, the buyer type and search name, the return
// card columns, the invoice problem notices). ExecuteUpdate/ExecuteDelete and raw SQL writes (UPDATE / DELETE FROM /
// INSERT INTO) skip them; today's writers of that kind repeat the hook's work themselves or rely on a repair pass. The one
// guard for that rule (it replaces SaveChangesHookArchitectureTests): the bypasses that exist are counted per file and table,
// a count that grows fails until its writer handles the hook's work (or names why it needs none) and the baseline is raised
// with that reason; a count that drops is only printed (lower the baseline), so a branch that removes a bypass never breaks
// another branch's merge. A bulk write whose table the scan cannot tell is printed, not counted.
public sealed partial class HookedTableBulkWriteArchitectureTests(ITestOutputHelper output)
{
    private const string Context = "src/MarketplaceHub.Infrastructure/Persistence/AppDbContext.cs";
    private const string AppendOnlyRowsFile = "src/MarketplaceHub.Infrastructure/Persistence/AppendOnlyRows.cs";
    private const string Unresolved = "?";

    [GeneratedRegex(@"\b(?<type>[A-Z]\w+) value =>", RegexOptions.CultureInvariant)]
    private static partial Regex OutboxArm();

    [GeneratedRegex(@"\bEntries<(?<type>[A-Z]\w+)>", RegexOptions.CultureInvariant)]
    private static partial Regex TrackedEntries();

    // An arm of the append-only guard's rule switch (AppendOnlyRows.Check, one pass since 17 Dec 2026): "AuditLog _ => 0," or "ProductChangeEntry _ when … => 2,".
    [GeneratedRegex(@"^[ \t]*(?<type>[A-Z]\w+)[ \t]+_(?:[ \t]+when\b[^\n]*)?[ \t]*=>[ \t]*\d+,", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex GuardRuleArm();

    // Any arm of that switch that returns a rule number, however it is written (the check that GuardRuleArm reads them all).
    [GeneratedRegex(@"=>[ \t]*\d+,", RegexOptions.CultureInvariant)]
    private static partial Regex AnyGuardRuleArm();

    [GeneratedRegex(@"\b(?<helper>[A-Z]\w+)\.\w+\(\s*(?:this|ChangeTracker)\b", RegexOptions.CultureInvariant)]
    private static partial Regex HookHelperCall();

    [GeneratedRegex(@"\.Execute(?<kind>Update|Delete)(?:Async)?\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex BulkWrite();

    [GeneratedRegex(@"\.(?<set>[A-Z]\w+)\b(?!\s*\()", RegexOptions.CultureInvariant)]
    private static partial Regex MemberAccess();

    [GeneratedRegex(@"\bSet<(?<entity>[A-Z]\w*)>\s*\(\s*\)", RegexOptions.CultureInvariant)]
    private static partial Regex SetOf();

    [GeneratedRegex(@"(?<![\w.])(?<root>[A-Za-z_]\w*)\s*(?:\([^;{}()\n]*\)\s*)?\??\.\s*(?:Where|AsQueryable|ExecuteUpdate|ExecuteDelete|Take|OrderBy|IgnoreQueryFilters|TagWith)\w*\b", RegexOptions.CultureInvariant)]
    private static partial Regex QueryRoot();

    [GeneratedRegex(@"\b(?<verb>UPDATE|DELETE\s+FROM|INSERT\s+INTO)\s+(?:ONLY\s+)?""?(?<schema>[a-z_]+)""?\.""?(?<table>[a-z_]+)""?", RegexOptions.CultureInvariant)]
    private static partial Regex SqlWrite();

    // Lines that are a // comment only; the text keeps its line count. SQL sits in strings, so the raw-SQL scan reads the
    // text itself, not the sanitised code.
    [GeneratedRegex(@"^[ \t]*//[^\n]*", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex FullLineComment();

    internal sealed record Hooks(HashSet<string> Types, HashSet<string> AppendOnlyOnly);

    // The entity types a SaveChanges hook of AppDbContext reads from the change tracker, from the source: the outbox events
    // of AppendDataChangeOutboxEvents (OutboxChange), the append-only guards and the other Entries<T> of AppDbContext, and the
    // Entries<T> of every helper SaveChanges hands its tracker or itself to (OrderBuyerTypes, ReturnCardColumns, …).
    // AppendOnlyOnly: the types only the append-only guard (AppendOnlyRows.Check) watches (it stops updates and deletes, so an INSERT skips nothing).
    internal static Hooks HookedTypes(IReadOnlyDictionary<string, string> files)
    {
        var context = files[Context];
        var outbox = Body(context, "OutboxChange(object entity)");
        var guard = Body(files[AppendOnlyRowsFile], "public static void Check(ChangeTracker changeTracker)");
        var types = OutboxArm().Matches(outbox).Select(x => x.Groups["type"].Value).ToHashSet(StringComparer.Ordinal);
        var others = new HashSet<string>(types, StringComparer.Ordinal);
        others.UnionWith(TrackedEntries().Matches(context.Replace(guard, "", StringComparison.Ordinal)).Select(x => x.Groups["type"].Value));
        foreach (var helper in HookHelperCall().Matches(context).Select(x => x.Groups["helper"].Value).Distinct())
            foreach (var (_, code) in files.Where(x => Regex.IsMatch(x.Value, $@"\bclass {helper}\b")))
                others.UnionWith(TrackedEntries().Matches(code).Select(x => x.Groups["type"].Value));
        var appendOnly = TrackedEntries().Matches(guard).Concat(GuardRuleArm().Matches(guard)).Select(x => x.Groups["type"].Value).ToHashSet(StringComparer.Ordinal);
        var all = new HashSet<string>(others, StringComparer.Ordinal);
        all.UnionWith(appendOnly);
        appendOnly.ExceptWith(others);
        return new(all, appendOnly);
    }

    // The text of a member from its signature to the end of its body ({ … } or => …;).
    private static string Body(string code, string signature)
    {
        var start = code.IndexOf(signature, StringComparison.Ordinal);
        if (start < 0) throw new InvalidOperationException($"The hook source has no {signature}: point HookedTableBulkWriteArchitectureTests at the renamed hook.");
        var open = code.IndexOf('{', start);
        return code[start..(ArchitectureSource.Closing(code, open) + 1)];
    }

    // DbSet property name → entity type name, from AppDbContext itself.
    internal static Dictionary<string, string> DbSets() =>
        typeof(AppDbContext).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(x => x.PropertyType.IsGenericType && x.PropertyType.GetGenericTypeDefinition() == typeof(DbSet<>))
            .ToDictionary(x => x.Name, x => x.PropertyType.GetGenericArguments()[0].Name, StringComparer.Ordinal);

    private static AppDbContext ModelOnlyContext() => TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=localhost;Database=model-only").Options);

    // "schema.table" → entity type name, from the model.
    internal static Dictionary<string, string> Tables()
    {
        using var db = ModelOnlyContext();
        return db.Model.GetEntityTypes().Where(e => e.GetTableName() is not null)
            .GroupBy(e => $"{e.GetSchema()}.{e.GetTableName()}", StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().ClrType.Name, StringComparer.Ordinal);
    }

    // Every ExecuteUpdate/ExecuteDelete with the entity type it writes ("?" when the scan cannot tell): the first DbSet or
    // Set<T>() its statement names; else what its chain starts at, followed up to four steps: a local (var x = …), a
    // parameter (IQueryable<T> x) or a method of the same file returning IQueryable<T>.
    internal static List<(int Line, string Kind, string Entity)> BulkWrites(string code, IReadOnlyDictionary<string, string> sets)
    {
        var entities = sets.Values.ToHashSet(StringComparer.Ordinal);
        var found = new List<(int, string, string)>();
        foreach (Match call in BulkWrite().Matches(code))
        {
            var start = code.LastIndexOf(';', call.Index) + 1;
            var statement = code[start..(call.Index + call.Length)];
            found.Add((ArchitectureSource.LineOf(code, call.Index), call.Groups["kind"].Value, Entity(statement, code[..call.Index], code, sets, entities) ?? Unresolved));
        }
        return found;
    }

    private static string? Entity(string statement, string before, string file, IReadOnlyDictionary<string, string> sets, HashSet<string> entities, int depth = 0)
    {
        if (MemberAccess().Matches(statement).Select(x => x.Groups["set"].Value).FirstOrDefault(sets.ContainsKey) is { } set) return sets[set];
        if (SetOf().Matches(statement).Select(x => x.Groups["entity"].Value).FirstOrDefault(entities.Contains) is { } named) return named;
        if (depth >= 4) return null;
        var roots = QueryRoot().Matches(statement).Select(x => x.Groups["root"].Value)
            .Concat(Regex.Matches(statement, @"(?<![\w.])(?<call>[A-Z]\w*)\s*\(").Select(x => x.Groups["call"].Value));
        foreach (var root in roots.Distinct())
        {
            // IQueryable<T> root (a parameter) or IQueryable<T> Root( (a method of the file), nearest declaration first; a
            // generic T is no entity and is passed over.
            var declared = Regex.Matches(before, $@"IQueryable<(?<type>[A-Z]\w*)>\??\s+{Regex.Escape(root)}\b").LastOrDefault()
                ?? Regex.Matches(file, $@"IQueryable<(?<type>[A-Z]\w*)>\??\s+{Regex.Escape(root)}\s*\(").FirstOrDefault();
            if (declared is not null && entities.Contains(declared.Groups["type"].Value)) return declared.Groups["type"].Value;
            // var root = <a query>; the query's own DbSet, variable, parameter or method.
            var assigned = Regex.Matches(before, $@"\b(?:var|IQueryable<\w+>)\s+{Regex.Escape(root)}\s*=(?<init>[^;]*)").LastOrDefault();
            if (assigned is not null && Entity(assigned.Groups["init"].Value, before[..assigned.Index], file, sets, entities, depth + 1) is { } entity) return entity;
        }
        return null;
    }

    // Every raw SQL write with its "schema.table" (any table; the caller keeps the hooked ones).
    internal static List<(int Line, string Verb, string Table)> SqlWrites(string text) =>
        SqlWrite().Matches(text).Select(x => (ArchitectureSource.LineOf(text, x.Index), x.Groups["verb"].Value, $"{x.Groups["schema"].Value}.{x.Groups["table"].Value}")).ToList();

    // Hooks that only look at rows the save adds (a job's metadata, the outbox's own duplicates): a bulk update or delete
    // adds no row, so it misses nothing there.
    private static readonly HashSet<string> AddedRowsOnly = new(StringComparer.Ordinal) { "IntegrationJob", "IntegrationOutboxEvent" };

    // The bypasses that exist on 7 Dec 2026 (merged main bb7d5d566), by file and entity (ExecuteUpdate/ExecuteDelete) or
    // file and table (raw SQL). Each was written knowing the hook (most say so where they stand): the hooks' own backfills
    // (OrderBuyerTypes, OrderCustomerSearchNames, ReturnCardColumns, ModelMirror, ProductModelLinks), columns no hook reads (a
    // link's health and last-seen times, a telemetry time, a pause or partial-send state kept in a cursor row), deletes that
    // announce themselves (CancelledReturnClaimCleanup), and the resets' and maintenance passes' SQL. A new one goes through
    // the tracker and SaveChanges, or is reviewed and listed here with its reason.
    internal static readonly Dictionary<string, int> Allowed = new(StringComparer.Ordinal)
    {
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductMediaWriteService.Reconcile.cs|ProductMedia"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/CancelledReturnClaimCleanup.cs|ReturnClaim"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/CancelledReturnClaimCleanup.cs|ReturnDecision"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/CancelledReturnClaimCleanup.cs|ReturnLine"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductDeleteService.cs|catalog.marketplace_variant_links"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductDeleteService.cs|catalog.product_attribute_assignments"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductDeleteService.cs|catalog.product_change_entries"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductDeleteService.cs|catalog.product_media"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductDeleteService.cs|catalog.product_variants"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductDeleteService.cs|catalog.products"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductDeleteService.cs|inventory.inventory_items"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductDeleteService.cs|inventory.stock_ledger_entries"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductDeleteService.cs|inventory.stock_reservations"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductDeleteService.cs|sales.order_lines"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductSaveVariantWrites.cs|catalog.marketplace_variant_links"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductSaveVariantWrites.cs|catalog.product_attribute_assignments"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductSaveVariantWrites.cs|catalog.product_change_entries"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductSaveVariantWrites.cs|catalog.product_media"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductSaveVariantWrites.cs|catalog.product_variants"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductSaveVariantWrites.cs|inventory.inventory_items"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductSaveVariantWrites.cs|inventory.stock_ledger_entries"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductSaveVariantWrites.cs|inventory.stock_reservations"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductSaveVariantWrites.cs|sales.order_lines"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ConnectionLeftovers.cs|catalog.marketplace_variant_links"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ConnectionLeftovers.cs|catalog.product_change_entries"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ConnectionLeftovers.cs|integration.platform_connections"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ConnectionLeftovers.cs|integration.sync_cursors"] = 1,
        // The typed figures of a store whose connection was removed: its orders went before them, so no kept report was worked out with them.
        ["src/MarketplaceHub.Infrastructure/Persistence/ConnectionLeftovers.cs|integration.store_cost_figures"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoiceDueScan.cs|Invoice"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/InvoiceReconciliationService.cs|Order"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/InvoiceReconciliationService.cs|ShipmentPackage"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/ListingVerificationService.cs|MarketplaceVariantLink"] = 5,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/MarketplaceJobProcessor.Telemetry.cs|PlatformConnection"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/PriceStockService.PttAvmPartialVariants.cs|SyncCursor"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/PriceStockService.cs|MarketplaceVariantLink"] = 3,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/ReactivationCatchUpNotice.cs|SyncCursor"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/VariantLinkBookkeeping.cs|MarketplaceVariantLink"] = 5,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobRetentionService.cs|catalog.product_change_entries"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobRetentionService.cs|ops.audit_logs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobRetentionService.cs|sales.order_status_history"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ModelMirror.cs|Product"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.FullReset.cs|billing.manual_order_invoice_delivery_states"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.FullReset.cs|billing.manual_order_invoice_documents"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.FullReset.cs|billing.marketplace_deliveries"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.FullReset.cs|billing.marketplace_delivery_states"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.FullReset.cs|catalog.marketplace_variant_links"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.FullReset.cs|catalog.product_change_entries"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.FullReset.cs|integration.sync_cursors"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.FullReset.cs|sales.marketplace_invoice_reference_history"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.FullReset.cs|sales.marketplace_questions"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|billing.invoice_documents"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|billing.invoice_lines"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|billing.invoice_party_snapshots"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|billing.invoice_submission_attempts"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|billing.invoices"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|billing.manual_order_invoice_delivery_states"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|billing.manual_order_invoice_documents"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|billing.marketplace_deliveries"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|billing.marketplace_delivery_states"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|catalog.marketplace_variant_links"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|catalog.product_attribute_assignments"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|catalog.product_change_entries"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|catalog.product_media"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|catalog.product_variants"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|catalog.products"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|integration.sync_cursors"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|inventory.inventory_items"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|inventory.stock_ledger_entries"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|inventory.stock_reservations"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|sales.marketplace_invoice_reference_history"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|sales.marketplace_questions"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|sales.order_lines"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|sales.order_status_history"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|sales.orders"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|sales.package_line_allocations"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|sales.return_claims"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|sales.return_decisions"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|sales.return_lines"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs|sales.shipment_packages"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OrderBuyerTypes.cs|Order"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OrderCustomerSearchNames.cs|Order"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OrderLineStockCarry.cs|inventory.stock_ledger_entries"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OrderLineStockCarry.cs|inventory.stock_reservations"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/PanelFactoryResetInventory.cs|catalog.product_attribute_assignments"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/PanelFactoryResetInventory.cs|catalog.product_media"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/PanelFactoryResetInventory.cs|catalog.products"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/PanelFactoryResetInventory.cs|sales.order_lines"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/PanelFactoryResetService.cs|integration.platform_connections"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductModelLinks.cs|Product"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductModelLinks.cs|ProductVariant"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductModelLinks.cs|catalog.product_media"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReturnCardColumns.cs|ReturnClaim"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ShipmentService.ShipmentActions.cs|Order"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ShipmentService.ShipmentActions.cs|sales.orders"] = 1,
        // The two cursor bulk writes moved here from PriceStockService.PttAvmPartialVariants and ReactivationCatchUpNotice (their counts above fell by one each).
        ["src/MarketplaceHub.Infrastructure/Persistence/SyncCursorWrites.cs|SyncCursor"] = 2,
        ["src/MarketplaceHub.Infrastructure/SizeCharts/SizeChartService.cs|catalog.product_size_charts"] = 1,
    };

    internal sealed record Scan(Dictionary<string, int> Counts, List<string> Places, List<string> Unresolved);

    internal static Scan Bypasses(IEnumerable<(string File, string Text)> sources, Hooks hooks, IReadOnlyDictionary<string, string> sets, IReadOnlyDictionary<string, string> tables)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var places = new List<string>();
        var unresolved = new List<string>();
        void Add(string key, string place)
        {
            counts[key] = counts.GetValueOrDefault(key) + 1;
            places.Add($"{key} at {place}");
        }
        foreach (var (file, text) in sources)
        {
            foreach (var (line, _, entity) in BulkWrites(ArchitectureSource.Code(text), sets))
            {
                if (entity == Unresolved) unresolved.Add($"{file}:{line}");
                else if (hooks.Types.Contains(entity) && !AddedRowsOnly.Contains(entity)) Add($"{file}|{entity}", $"{file}:{line}");
            }
            foreach (var (line, verb, table) in SqlWrites(FullLineComment().Replace(text, "")))
            {
                if (!tables.TryGetValue(table, out var entity) || !hooks.Types.Contains(entity) || AddedRowsOnly.Contains(entity)) continue;
                // A row added with SQL skips nothing on a table only the append-only guard watches.
                if (verb.StartsWith("INSERT", StringComparison.Ordinal) && hooks.AppendOnlyOnly.Contains(entity)) continue;
                Add($"{file}|{table}", $"{file}:{line}");
            }
        }
        return new(counts, places, unresolved);
    }

    internal static IEnumerable<(string File, string Text)> Sources()
    {
        var root = TestRepository.Root();
        var separator = Path.DirectorySeparatorChar;
        return Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{separator}obj{separator}", StringComparison.Ordinal) && !file.Contains($"{separator}bin{separator}", StringComparison.Ordinal)
                && !file.Contains($"{separator}Migrations{separator}", StringComparison.Ordinal) && !file.Contains($"{separator}MarketplaceHub.Web{separator}", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(file => (Path.GetRelativePath(root, file).Replace('\\', '/'), File.ReadAllText(file)));
    }

    // The append-only types are read from the guard's switch arms: an arm the pattern does not read (written without "_", say) would drop its
    // type from the hooked set without a sound. Every arm is read, and what is read is the AppendOnlyGuard step's own list.
    [Fact]
    public void Every_rule_of_the_append_only_guard_is_read_from_its_source()
    {
        var files = ArchitectureSource.Files("src").ToDictionary(x => x.File, x => x.Code, StringComparer.Ordinal);
        var guard = Body(files[AppendOnlyRowsFile], "public static void Check(ChangeTracker changeTracker)");
        var read = GuardRuleArm().Matches(guard).Select(x => x.Groups["type"].Value).ToList();
        Assert.Equal(AnyGuardRuleArm().Matches(guard).Count, read.Count);
        var named = SaveHooks.Pipeline.Single(x => x.Name == SaveHooks.AppendOnlyGuard).Triggers.Select(x => x.Name);
        Assert.Equal(named.Order(StringComparer.Ordinal), read.Order(StringComparer.Ordinal));
    }

    internal static Hooks RepositoryHooks() => HookedTypes(ArchitectureSource.Files("src").ToDictionary(x => x.File, x => x.Code, StringComparer.Ordinal));

    [Fact]
    public void No_new_write_skips_the_SaveChanges_hooks_of_its_table()
    {
        var scan = Bypasses(Sources(), RepositoryHooks(), DbSets(), Tables());
        if (scan.Unresolved.Count > 0)
            output.WriteLine("Bulk writes whose table the scan cannot tell (not counted; check a new one by hand):\n    " + string.Join("\n    ", scan.Unresolved));
        var ratchet = ArchitectureSource.Compare(scan.Counts, Allowed);
        var grownKeys = ratchet.Grown.Select(x => x[..x.IndexOf(": ", StringComparison.Ordinal)]).ToHashSet(StringComparer.Ordinal);
        ArchitectureSource.AssertNotGrown(ratchet, nameof(HookedTableBulkWriteArchitectureTests),
            "ExecuteUpdate/ExecuteDelete or raw SQL skips AppDbContext's SaveChanges hooks of this table: write it through the tracker, or do the " +
            "hook's work in the writer (an outbox event, the card columns, …) and raise the baseline (file|entity or file|schema.table) with the reason.",
            output, scan.Places.Where(place => grownKeys.Contains(place[..place.IndexOf(" at ", StringComparison.Ordinal)])));
    }

    // Nothing SaveChangesHookArchitectureTests protected becomes unprotected: its hooked entities (the outbox read by
    // invoking AppDbContext.OutboxChange, and its list of the other hooks) are all in the set derived from the source here.
    [Fact]
    public void The_hooked_tables_are_read_from_the_hooks_themselves()
    {
        var hooks = RepositoryHooks();
        var outbox = typeof(AppDbContext).GetMethod("OutboxChange", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("AppDbContext.OutboxChange was renamed: point this test at the outbox hook's entity switch.");
        using var db = ModelOnlyContext();
        var outboxTypes = db.Model.GetEntityTypes().Select(e => e.ClrType).Distinct()
            .Where(type => !type.IsAbstract && type.GetConstructor(Type.EmptyTypes) is not null && outbox.Invoke(null, [RuntimeHelpers.GetUninitializedObject(type)]) is not null)
            .Select(type => type.Name).ToList();
        Assert.NotEmpty(outboxTypes);
        Assert.All(outboxTypes, type => Assert.Contains(type, hooks.Types));
        // The other hooks SaveChangesHookArchitectureTests listed by hand (ReturnCardColumns, OrderBuyerTypes,
        // OrderCustomerSearchNames, InvoiceProblemNotices, ProductModelLinks, CatalogListGenerations, ChannelOfferSendMarks,
        // TrackSyncCursorProgress, the append-only guard).
        Assert.All(new[]
        {
            nameof(ReturnClaim), nameof(ReturnLine), nameof(ReturnDecision), nameof(Order), nameof(Invoice), nameof(ShipmentPackage),
            nameof(Product), nameof(ProductVariant), nameof(ProductAttributeAssignment), nameof(ProductSizeChart), nameof(ProductMedia),
            nameof(MarketplaceVariantLink), nameof(SyncCursor), nameof(AuditLog), nameof(OrderStatusHistory), nameof(ProductChangeEntry),
            nameof(InvoiceLine), nameof(InvoicePartySnapshot), nameof(InvoiceDocument), nameof(InvoiceSubmissionAttempt),
            nameof(MarketplaceDelivery), nameof(MarketplaceInvoiceReferenceHistory),
        }, type => Assert.Contains(type, hooks.Types));
        Assert.Equal(new[] { "AuditLog", "InvoicePartySnapshot", "InvoiceSubmissionAttempt", "OrderStatusHistory", "ProductChangeEntry" }, hooks.AppendOnlyOnly.Order(StringComparer.Ordinal));
        Assert.DoesNotContain("PriceStockSendLog", hooks.Types);
    }

    [Theory]
    // A DbSet or Set<T>() named in the statement.
    [InlineData("await db.Orders.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Note, note), ct);", "Order")]
    [InlineData("await db.Set<Invoice>().Where(x => x.Id == id).ExecuteUpdateAsync(s => s, ct);", "Invoice")]
    [InlineData("await db.PriceStockSendLogs.Where(x => x.At < cut).ExecuteDeleteAsync(ct);", "PriceStockSendLog")]
    // A query held in a variable (two steps), a parameter or returned by a method of the same file (declared after the call too).
    [InlineData("var rows = db.ShipmentPackages.Where(x => x.Id == id);\nvar older = rows.Where(x => x.V < 3);\nif (go) await older.Take(10).ExecuteDeleteAsync(ct);", "ShipmentPackage")]
    [InlineData("Task M(IQueryable<ReturnLine> lines) => lines.ExecuteDeleteAsync(ct);", "ReturnLine")]
    [InlineData("var q = Open();\nawait q.Where(x => x.A).ExecuteUpdateAsync(s => s, ct);\nIQueryable<Invoice> Open() => null!;", "Invoice")]
    // Another file's helper and a generic T cannot be told.
    [InlineData("await Helper(db).ExecuteDeleteAsync(ct);", "?")]
    [InlineData("async Task PurgeAny<T>(IQueryable<T> rows) => await rows.ExecuteDeleteAsync();", "?")]
    public void The_scanner_finds_the_table_of_a_bulk_write(string source, string entity)
    {
        var sets = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Orders"] = "Order",
            ["PriceStockSendLogs"] = "PriceStockSendLog",
            ["ShipmentPackages"] = "ShipmentPackage",
            ["Invoices"] = "Invoice",
            ["ReturnLines"] = "ReturnLine",
        };
        Assert.Equal(entity, Assert.Single(BulkWrites(ArchitectureSource.Code(source), sets)).Entity);
    }

    // SaveChangesHookArchitectureTests' sample, on the real hooks, sets and tables: what is counted and what is left out.
    [Fact]
    public void The_scan_counts_tracker_and_sql_bypasses_on_hooked_tables_only()
    {
        const string code = """
            await db.ReturnClaims.Where(x => x.TenantId == tenantId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.TabGroup, (string?)null), cancellationToken);
            await db.IntegrationJobs.Where(x => x.Id == id).ExecuteDeleteAsync(cancellationToken);
            await db.Set<Invoice>().Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Version, 2L));
            await Helper(db).ExecuteDeleteAsync();
            // await db.Orders.ExecuteDeleteAsync(); a comment is not code
            await db.Database.ExecuteSqlRawAsync("UPDATE sales.return_claims SET \"TabGroup\" = NULL; INSERT INTO ops.audit_logs (\"Action\") VALUES ('x'); DELETE FROM ops.audit_logs WHERE false; UPDATE integration.jobs SET \"Status\" = 'x'");
            var jobs = db.IntegrationJobs.Where(x => x.Status == JobStatus.Dead);
            await jobs.ExecuteDeleteAsync();
            var stale = db.Orders.Where(x => x.TenantId == tenantId);
            var older = stale.Where(x => x.Version < 3);
            await older.Take(10).ExecuteUpdateAsync(s => s.SetProperty(x => x.Version, 1L));
            async Task Purge(IQueryable<ReturnLine> lines) => await lines.ExecuteDeleteAsync();
            async Task PurgeAny<T>(IQueryable<T> rows) => await rows.ExecuteDeleteAsync();
            await Row(db, id).Where(x => x.Version == 1).ExecuteUpdateAsync(s => s.SetProperty(x => x.Version, 2L));
            IQueryable<SyncCursor> Row(AppDbContext db, Guid id) => db.SyncCursors.Where(x => x.Id == id);
            await db.Database.ExecuteSqlRawAsync("INSERT INTO sales.orders (\"Id\") VALUES (1)");
            """;
        var scan = Bypasses([("src/Example.cs", code)], RepositoryHooks(), DbSets(), Tables());
        Assert.Equal(new Dictionary<string, int>
        {
            ["src/Example.cs|ReturnClaim"] = 1,
            ["src/Example.cs|Invoice"] = 1,
            ["src/Example.cs|Order"] = 1,
            ["src/Example.cs|ReturnLine"] = 1,
            ["src/Example.cs|SyncCursor"] = 1,
            ["src/Example.cs|sales.return_claims"] = 1,
            // The INSERT into the append-only audit log skips nothing; the DELETE does. An INSERT into an outbox table counts.
            ["src/Example.cs|ops.audit_logs"] = 1,
            ["src/Example.cs|sales.orders"] = 1,
        }, scan.Counts);
        Assert.Equal(2, scan.Unresolved.Count);
        // Against the real baseline every key is new: the guard fails; the repository's listed files are only "fewer".
        var ratchet = ArchitectureSource.Compare(scan.Counts, Allowed);
        Assert.Equal(scan.Counts.Count, ratchet.Grown.Count);
        Assert.ThrowsAny<Exception>(() => ArchitectureSource.AssertNotGrown(ratchet, "Sample", "rule", output));
        ArchitectureSource.AssertNotGrown(ratchet with { Grown = [] }, "Sample", "rule", output);
    }
}
