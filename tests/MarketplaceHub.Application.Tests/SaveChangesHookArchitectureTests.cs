using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-002 / COD-001 (audit 6 Dec 2026, roadmap O2): AppDbContext.SaveChangesAsync runs hooks on the rows it saves (the
// outbox events, the Returns card columns, the order's buyer type and search name, the invoice problem notices, the model
// links, the product list's rule-check generation, the offers' send marks, the sync cursor's progress, the append-only
// guards). An ExecuteUpdate/ExecuteDelete or a raw SQL write on such a table skips them; today's writers of that kind
// repeat the hook's work themselves or rely on a repair pass. Moving the hooks out of SaveChanges (generated columns,
// triggers, one ChangeEvents.Append helper) is the long step; until then this test keeps the bypasses from growing
// unnoticed: a new one fails here until its writer handles the hook's work (or names why it needs none) and the
// baseline below is raised with that reason. A count that went down is reported in the test output (lower the baseline;
// not a failure, so a branch that removes a bypass never breaks another one's merge), as check-css-growth does. A bulk
// write whose table the scan cannot tell (a query a helper method returns) is listed in the test output only: counting it
// would fail a new bulk write on an unhooked table for nothing.
public sealed partial class SaveChangesHookArchitectureTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Unresolved = "?";

    private const string AppendOnly = "GuardAppendOnlyAudit";

    // The hooks besides the outbox events (whose entities are read from AppDbContext.OutboxChange itself).
    private static readonly Dictionary<Type, string[]> OtherHooks = new()
    {
        [typeof(ReturnClaim)] = ["ReturnCardColumns"],
        [typeof(ReturnLine)] = ["ReturnCardColumns"],
        [typeof(ReturnDecision)] = ["ReturnCardColumns"],
        [typeof(Order)] = ["OrderBuyerTypes", "OrderCustomerSearchNames", "InvoiceProblemNotices (no-invoice-due recheck)"],
        [typeof(Invoice)] = ["InvoiceProblemNotices"],
        [typeof(ShipmentPackage)] = ["InvoiceProblemNotices (recheck, review marks)"],
        [typeof(Product)] = ["ProductModelLinks", "CatalogListGenerations"],
        [typeof(ProductVariant)] = ["ProductModelLinks", "CatalogListGenerations"],
        [typeof(ProductAttributeAssignment)] = ["ProductModelLinks"],
        [typeof(ProductSizeChart)] = ["ProductModelLinks"],
        [typeof(ProductMedia)] = ["ProductModelLinks"],
        [typeof(MarketplaceVariantLink)] = ["ChannelOfferSendMarks (readdressed offers)"],
        [typeof(SyncCursor)] = ["TrackSyncCursorProgress"],
        [typeof(AuditLog)] = [AppendOnly],
        [typeof(OrderStatusHistory)] = [AppendOnly],
        [typeof(ProductChangeEntry)] = [AppendOnly],
        [typeof(InvoiceLine)] = [AppendOnly],
        [typeof(InvoicePartySnapshot)] = [AppendOnly],
        [typeof(InvoiceDocument)] = [AppendOnly],
        [typeof(InvoiceSubmissionAttempt)] = [AppendOnly],
        [typeof(MarketplaceDelivery)] = [AppendOnly],
        [typeof(MarketplaceInvoiceReferenceHistory)] = [AppendOnly],
    };

    // The bypasses as of 7 Dec 2026, per hooked entity (ExecuteUpdate/ExecuteDelete on its DbSet, directly or through a
    // local/parameter query) and per hooked table (raw SQL UPDATE / DELETE FROM / INSERT INTO). Raise a number only with the
    // reason the new writer needs no hook, or how it does the hook's work.
    private static readonly Dictionary<string, int> Baseline = new(StringComparer.Ordinal)
    {
        ["Invoice"] = 1,
        // 9 of them (the link-health bookkeeping of ListingVerificationService, PriceStockService and VariantLinkBookkeeping)
        // write through a local or a same-file query method: counted since the scan follows those (review, 7 Dec 2026).
        ["MarketplaceVariantLink"] = 13,
        ["Order"] = 4,
        ["PlatformConnection"] = 1,
        ["Product"] = 4,
        ["ProductMedia"] = 1,
        ["ProductVariant"] = 1,
        ["ReturnClaim"] = 2,
        ["ReturnDecision"] = 1,
        ["ReturnLine"] = 1,
        ["ShipmentPackage"] = 1,
        // 2 of them: PttAvmPartialVariants' versioned cursor writes through its Row(...) query (counted since 7 Dec 2026).
        ["SyncCursor"] = 4,
        ["billing.invoice_documents"] = 1,
        ["billing.invoice_lines"] = 1,
        ["billing.invoice_party_snapshots"] = 1,
        ["billing.invoice_submission_attempts"] = 1,
        ["billing.invoices"] = 2,
        ["billing.manual_order_invoice_delivery_states"] = 3,
        ["billing.manual_order_invoice_documents"] = 2,
        ["billing.marketplace_deliveries"] = 2,
        ["billing.marketplace_delivery_states"] = 2,
        ["catalog.marketplace_variant_links"] = 6,
        ["catalog.product_attribute_assignments"] = 5,
        ["catalog.product_change_entries"] = 6,
        ["catalog.product_media"] = 5,
        ["catalog.product_size_charts"] = 1,
        ["catalog.product_variants"] = 3,
        ["catalog.products"] = 4,
        ["integration.platform_connections"] = 3,
        ["integration.sync_cursors"] = 3,
        ["inventory.inventory_items"] = 3,
        ["inventory.stock_ledger_entries"] = 4,
        ["inventory.stock_reservations"] = 4,
        ["ops.audit_logs"] = 2,
        ["sales.marketplace_invoice_reference_history"] = 2,
        ["sales.marketplace_questions"] = 2,
        ["sales.order_lines"] = 5,
        ["sales.order_status_history"] = 2,
        ["sales.orders"] = 2,
        ["sales.package_line_allocations"] = 1,
        ["sales.return_claims"] = 1,
        ["sales.return_decisions"] = 1,
        ["sales.return_lines"] = 1,
        ["sales.shipment_packages"] = 1,
    };

    [Fact]
    public void Every_hooked_entity_is_mapped_and_the_outbox_hook_is_read_from_the_context()
    {
        var hooked = HookedEntities();
        Assert.Contains(typeof(PlatformConnection), hooked.Keys);
        Assert.Contains("outbox events", hooked[typeof(Order)]);
        Assert.All(OtherHooks.Keys, type => Assert.Contains(type, hooked.Keys));
    }

    [Fact]
    public void The_writes_that_skip_the_save_hooks_do_not_grow()
    {
        var counts = Bypasses();
        if (counts.Remove(Unresolved, out var unresolved))
            output.WriteLine($"Bulk writes whose table the scan cannot tell (not counted; check a new one by hand):\n    {string.Join("\n    ", unresolved.Places)}");
        var grown = counts.Where(x => x.Value.Count > Baseline.GetValueOrDefault(x.Key))
            .Select(x => $"{x.Key}: {x.Value.Count} (baseline {Baseline.GetValueOrDefault(x.Key)}), hooks {x.Value.Hooks}\n    {string.Join("\n    ", x.Value.Places)}")
            .ToList();
        var shrunk = Baseline.Where(x => x.Value > (counts.TryGetValue(x.Key, out var found) ? found.Count : 0))
            .Select(x => $"{x.Key}: {(counts.TryGetValue(x.Key, out var found) ? found.Count : 0)} (baseline {x.Value})").ToList();
        Assert.True(grown.Count == 0,
            "A write skips the SaveChanges hooks of its table. Write it through the tracker, or do the hook's work in the writer (an outbox event, the card columns, ...) and raise the baseline in SaveChangesHookArchitectureTests with the reason:\n"
            + string.Join("\n", grown));
        if (shrunk.Count > 0) output.WriteLine("Fewer writes skip the hooks than the baseline says; lower it:\n" + string.Join("\n", shrunk));
    }

    // The scan itself: what it counts and what it leaves out.
    [Fact]
    public void The_scan_counts_tracker_bypasses_on_hooked_tables_only()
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
            """;
        var counts = Bypasses([("src/Example.cs", FullLineComment().Replace(code, ""))]).ToDictionary(x => x.Key, x => x.Value.Count);
        // A bulk write through a local (two steps), a parameter or a same-file IQueryable method is placed on its table: Order,
        // ReturnLine and SyncCursor are hooked, the jobs are not; a query from another file's helper and a generic T cannot be
        // told and are only listed.
        Assert.Equal(new Dictionary<string, int>
        {
            ["ReturnClaim"] = 1,
            ["Invoice"] = 1,
            ["Order"] = 1,
            ["ReturnLine"] = 1,
            ["SyncCursor"] = 1,
            [Unresolved] = 2,
            ["sales.return_claims"] = 1,
            ["ops.audit_logs"] = 1
        }, counts);
    }

    private sealed record Found(int Count, string Hooks, List<string> Places);

    private static Dictionary<string, Found> Bypasses() => Bypasses(Sources());

    private static Dictionary<string, Found> Bypasses(IEnumerable<(string File, string Text)> sources)
    {
        var hooked = HookedEntities();
        using var db = ModelOnlyContext();
        var sets = typeof(AppDbContext).GetProperties()
            .Where(p => p.PropertyType.IsGenericType && p.PropertyType.GetGenericTypeDefinition() == typeof(DbSet<>))
            .ToDictionary(p => p.Name, p => p.PropertyType.GetGenericArguments()[0], StringComparer.Ordinal);
        var tables = db.Model.GetEntityTypes().Where(e => e.GetTableName() is not null && hooked.ContainsKey(e.ClrType))
            .ToDictionary(e => $"{e.GetSchema()}.{e.GetTableName()}", e => e.ClrType, StringComparer.Ordinal);
        // A mapped entity by its class name (Set<Order>(), IQueryable<Order>); null for anything else (a generic T).
        var mapped = db.Model.GetEntityTypes().Select(e => e.ClrType).Distinct().ToList();
        Type? EntityNamed(string name) => mapped.FirstOrDefault(t => t.Name == name);
        var found = new Dictionary<string, Found>(StringComparer.Ordinal);
        void Add(string key, string hooks, string place)
        {
            var current = found.GetValueOrDefault(key) ?? new Found(0, hooks, []);
            current.Places.Add(place);
            found[key] = current with { Count = current.Count + 1 };
        }

        // The entity a bulk write's query starts from: the first DbSet (db.Orders, Set<Order>()) of the statement; else what
        // the chain starts at: a local or a parameter (its nearest declaration before the call: var x = ...; IQueryable<Order> x)
        // or a method of the same file returning IQueryable<Order>, followed through a few such steps. Null when it cannot be
        // told (a query from another file's helper, a generic T).
        Type? Root(string text, int start, int end, int depth)
        {
            var statement = text[start..end];
            var direct = SetReference().Matches(statement)
                .Select(m => m.Groups["set"].Success && sets.TryGetValue(m.Groups["set"].Value, out var type) ? type
                    : m.Groups["entity"].Success ? EntityNamed(m.Groups["entity"].Value) : null)
                .FirstOrDefault(type => type is not null);
            if (direct is not null || depth >= 4) return direct;
            foreach (Match head in ChainHead().Matches(statement))
            {
                var name = Regex.Escape(head.Groups["name"].Value);
                Type? resolved = null;
                if (head.Groups["call"].Success)
                {
                    if (Regex.Match(text, $@"\bIQueryable<(?<entity>\w+)>\??\s+{name}\s*\(") is { Success: true } method)
                        resolved = EntityNamed(method.Groups["entity"].Value);
                }
                else if (Regex.Matches(text[..end], $@"\bvar\s+{name}\s*=|\bIQueryable<(?<entity>\w+)>\??\s+{name}\b").LastOrDefault() is { } declaration)
                {
                    var initializerEnd = text.IndexOf(';', declaration.Index);
                    resolved = declaration.Groups["entity"].Success ? EntityNamed(declaration.Groups["entity"].Value)
                        : initializerEnd < 0 ? null : Root(text, declaration.Index + declaration.Length, initializerEnd, depth + 1);
                }
                // A name that leads to no table (a condition's local, an id array) is passed over for the next one.
                if (resolved is not null) return resolved;
            }
            return null;
        }

        foreach (var (file, text) in sources)
        {
            foreach (Match call in ExecuteCall().Matches(text))
            {
                var start = text.LastIndexOf(';', call.Index) + 1;
                var root = Root(text, start, call.Index + call.Length, 0);
                var place = $"{file}:{LineOf(text, call.Index)}";
                if (root is null) Add(Unresolved, "unknown table", place);
                else if (hooked.TryGetValue(root, out var hooks)) Add(root.Name, hooks, place);
            }
            foreach (Match write in SqlWrite().Matches(text))
            {
                var table = $"{write.Groups["schema"].Value}.{write.Groups["table"].Value}";
                if (!tables.TryGetValue(table, out var type)) continue;
                // A row added with SQL skips nothing on a table only the append-only guard watches (it stops updates and deletes).
                if (write.Groups["verb"].Value.StartsWith("INSERT", StringComparison.Ordinal) && hooked[type] == AppendOnly) continue;
                Add(table, hooked[type], $"{file}:{LineOf(text, write.Index)}");
            }
        }
        return found;
    }

    // Each hooked entity with the hooks that watch it.
    private static Dictionary<Type, string> HookedEntities()
    {
        using var db = ModelOnlyContext();
        var outbox = typeof(AppDbContext).GetMethod("OutboxChange", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("AppDbContext.OutboxChange was renamed: point this test at the outbox hook's entity switch.");
        var result = new Dictionary<Type, string>();
        foreach (var type in db.Model.GetEntityTypes().Select(e => e.ClrType).Distinct())
        {
            var hooks = new List<string>();
            if (!type.IsAbstract && type.GetConstructor(Type.EmptyTypes) is not null && outbox.Invoke(null, [RuntimeHelpers.GetUninitializedObject(type)]) is not null)
                hooks.Add("outbox events");
            if (OtherHooks.TryGetValue(type, out var others)) hooks.AddRange(others);
            if (hooks.Count > 0) result[type] = string.Join(", ", hooks);
        }
        return result;
    }

    private static AppDbContext ModelOnlyContext() => new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=localhost;Database=model-only").Options);

    private static IEnumerable<(string File, string Text)> Sources()
    {
        var root = TestRepository.Root();
        var separator = Path.DirectorySeparatorChar;
        return Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{separator}obj{separator}", StringComparison.Ordinal) && !file.Contains($"{separator}bin{separator}", StringComparison.Ordinal)
                && !file.Contains($"{separator}Migrations{separator}", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(file => (Path.GetRelativePath(root, file).Replace('\\', '/'), FullLineComment().Replace(File.ReadAllText(file), "")));
    }

    private static int LineOf(string text, int index) => text.AsSpan(0, index).Count('\n') + 1;

    [GeneratedRegex(@"\.Execute(?:Update|Delete)(?:Async)?\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex ExecuteCall();

    // A DbSet of the context (db.Orders, context.Invoices, this.ReturnClaims) or Set<Entity>().
    [GeneratedRegex(@"\b\w+\.(?<set>[A-Z]\w*)\b(?!\s*[(<])|\bSet<(?<entity>\w+)>\s*\(\s*\)", RegexOptions.CultureInvariant)]
    private static partial Regex SetReference();

    // The identifiers a bulk write's call chain may start at, in order: a name followed by a member access (jobs in
    // "await jobs.Where(..)") or a call (Row in "Row(db, id).Where(..)").
    [GeneratedRegex(@"(?<![\w.])(?!(?:await|return|var|new|this|base|typeof|async|static|if|while|foreach|nameof)\b)(?<name>[A-Za-z_]\w*)\s*(?:(?<call>\()|\??\.\s*[A-Za-z_])", RegexOptions.CultureInvariant)]
    private static partial Regex ChainHead();

    [GeneratedRegex(@"\b(?<verb>UPDATE|DELETE\s+FROM|INSERT\s+INTO)\s+(?:ONLY\s+)?""?(?<schema>[a-z_]+)""?\.""?(?<table>[a-z_]+)""?", RegexOptions.CultureInvariant)]
    private static partial Regex SqlWrite();

    // Lines that are a // comment only; the text keeps its line count.
    [GeneratedRegex(@"^[ \t]*//[^\n]*", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex FullLineComment();
}
