using System.Text.RegularExpressions;
using Xunit;
using Xunit.Abstractions;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// Tenant plan, task 1.5: the save guard and the tenant scope's error do not see raw SQL, and a bulk update or delete passes the
// save guard by. So every one of them is classed here:
//   tenant  the text itself binds its tenant table to one tenant. Found by the scan; a text whose tenant condition stands in
//           another piece of the same statement is listed, with where it stands.
//   id      it names rows by ids the code before it read inside one tenant.
//   all     it works for every tenant on purpose (upkeep, the queue, a person's own sessions).
//   shared  it touches no tenant table. Found by the scan for SQL.
// What the scan cannot class by itself must stand in RawSqlTenantInventory with its reason; a new one turns this red.
//
// How the texts are counted: every string literal under src (without the migrations and the web) in which FROM, JOIN, UPDATE, INTO,
// USING or TRUNCATE is followed by schema.table or by a name filled in at run time. The literals are counted, not the calls that run
// them, so a text built elsewhere and handed to a call is seen where it is written. Bulk writes are the ExecuteUpdate and
// ExecuteDelete calls, each read with the expression in front of it.
public sealed partial class RawSqlTenantInventoryTests(ITestOutputHelper output)
{
    [GeneratedRegex("""(?<skip>//[^\n]*|/\*.*?\*/|'(?:\\.|[^'\\\n])+')|(?<text>\$*"{3,}.*?"{3,}|(?:\$@|@\$|@)"(?:""|[^"])*"|\$?"(?:\\.|[^"\\\n])*")""", RegexOptions.Singleline)]
    private static partial Regex Literal();

    // Read with the quotes around names taken away. A text that ends behind the word goes on with a name from the code.
    [GeneratedRegex(@"\b(?:FROM|JOIN|(?<!FOR\s)UPDATE|INTO|USING|TRUNCATE(?:\s+TABLE)?)\s+(?:ONLY\s+)?(?<table>[a-z_]+\.[a-z_]+|\{|$)")]
    private static partial Regex Use();

    // The same words in small letters stand in sentences too: only a table's name behind them makes the text SQL.
    [GeneratedRegex(@"\b(?:from|join|update|into|using|truncate(?:\s+table)?)\s+(?:only\s+)?(?<table>[a-z_]+\.[a-z_]+)", RegexOptions.IgnoreCase)]
    private static partial Regex AnyCaseUse();

    // "TenantId" = @value, {value}, $1 or = ANY(@values), or an INSERT that names the column.
    [GeneratedRegex("""\\?"TenantId\\?"\s*=\s*(?:ANY\s*\(\s*)?(?:@|\{|\$\d)|INSERT\s+INTO\s[^()]*\([^)]*TenantId""")]
    private static partial Regex OneTenant();

    // A condition that drops out when no tenant is given: the text serves every tenant too.
    [GeneratedRegex("""(?:@\w*|\{[^{}]*)[tT]enant(?:\w*|[^{}]*\})(?:::uuid|\s+AS\s+uuid\))?\s+IS\s+NULL\s+OR|[tT]enant\w*\s+is\s+null\s*\?\s*(?:""|string\.Empty)""")]
    private static partial Regex OptionalTenant();

    // In a list of columns the text is no condition: an update there gives its rows to the tenant, whosever they are.
    [GeneratedRegex(@"\b(?:SET|SELECT)\b(?:(?!\b(?:WHERE|FROM|ON)\b).)*$", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex InColumns();

    [GeneratedRegex(@"\bUNION\b|;", RegexOptions.IgnoreCase)]
    private static partial Regex Cut();

    [GeneratedRegex(@"\bOR\b", RegexOptions.IgnoreCase)]
    private static partial Regex SqlOr();

    [GeneratedRegex(@"\.Execute(?:Update|Delete)(?:Async)?\s*\(")]
    private static partial Regex Bulk();

    [GeneratedRegex(@"\bTenantId\s*==|==\s*(?:\w+\.)*TenantId\b|\.Contains\(\s*(?:\w+\.)*TenantId\b")]
    private static partial Regex BulkOneTenant();

    // Two rows compared with each other name no tenant.
    [GeneratedRegex(@"\b(?<left>\w+)\.TenantId\s*==\s*(?<right>\w+)\.TenantId\b")]
    private static partial Regex RowWithRow();

    [GeneratedRegex(@"\b(?<name>\w+)\s*=>")]
    private static partial Regex Parameter();

    [GeneratedRegex(@"\|\|")]
    private static partial Regex CodeOr();

    [GeneratedRegex(@"\.SetProperty\(\s*\w+\s*=>\s*\w+\.TenantId\b")]
    private static partial Regex GivesAway();

    // A row that was not read is taken for a stored one: the save guard then believes the tenant it is given.
    [GeneratedRegex(@"\.(?:Attach|AttachRange|Update|UpdateRange|TrackGraph)\s*\(|\bState\s*=\s*EntityState\.(?:Modified|Deleted)\b|\.Remove(?:Range)?\(\s*new\b")]
    private static partial Regex TakenAsStored();

    [GeneratedRegex(@"\b(?:AcrossTenants|IgnoreQueryFilters)\s*\(")]
    private static partial Regex BulkEveryTenant();

    // The condition holds for the whole of its own bracket: no OR stands beside it there.
    private static bool AloneInItsBracket(string text, int index, Regex or)
    {
        var (from, to) = (index, index);
        for (var depth = 0; from > 0; from--) if (text[from - 1] == ')') depth++; else if (text[from - 1] == '(' && depth-- == 0) break;
        for (var depth = 0; to < text.Length; to++) if (text[to] == '(') depth++; else if (text[to] == ')' && depth-- == 0) break;
        return !or.Matches(text[from..to]).Any(found => Depth(text, from, from + found.Index) == 0);
    }

    private static int Depth(string text, int from, int to) => text[from..to].Count(c => c == '(') - text[from..to].Count(c => c == ')');

    private static bool Binds(string sql) => !OptionalTenant().IsMatch(sql)
        && OneTenant().Matches(sql).Any(x => x.Value.StartsWith("INSERT", StringComparison.Ordinal) || !InColumns().IsMatch(sql[..x.Index]) && AloneInItsBracket(sql, x.Index, SqlOr()));

    // Each statement, and each half of a union, that names a tenant table binds it.
    private static bool BindsEveryPart(string text, IReadOnlySet<string> tenantTables)
    {
        var sql = Regex.Replace(text, @"--[^\n]*", "");
        var cuts = Cut().Matches(sql).Select(x => x.Index).Append(sql.Length);
        var from = 0;
        foreach (var to in cuts)
        {
            if (Tables(sql[from..to]).Any(table => table == "{" || tenantTables.Contains(table)) && !Binds(sql[from..to])) return false;
            from = to;
        }
        return true;
    }

    private static HashSet<string> Tables(string text)
    {
        var names = text.Replace("\\\"", "", StringComparison.Ordinal).Replace("\"", "", StringComparison.Ordinal);
        return [.. Use().Matches(names).Select(use => use.Groups["table"].Value is { Length: > 0 } table ? table : "{"), .. AnyCaseUse().Matches(names).Select(use => use.Groups["table"].Value.ToLowerInvariant())];
    }

    private static bool BindsBulk(string expression)
    {
        var rows = Parameter().Matches(expression).Select(x => x.Groups["name"].Value).ToHashSet(StringComparer.Ordinal);
        var together = RowWithRow().Matches(expression).Where(x => rows.Contains(x.Groups["left"].Value) && rows.Contains(x.Groups["right"].Value)).ToList();
        return BulkOneTenant().Matches(expression).Any(x => !together.Any(pair => x.Index >= pair.Index && x.Index < pair.Index + pair.Length) && AloneInItsBracket(expression, x.Index, CodeOr()));
    }

    internal sealed record Finding(string File, int Line, string Class, string Text);

    private static HashSet<string> TenantTables() => File.ReadLines(Path.Combine(TestRepository.Root(), "tests/MarketplaceHub.Application.Tests/TenantEntityInventory.txt"))
        .Where(line => !line.StartsWith('#') && line.Contains('|', StringComparison.Ordinal)).Select(line => line.Split('|'))
        .Where(parts => parts[2].StartsWith("tenant", StringComparison.Ordinal)).Select(parts => parts[1]).ToHashSet(StringComparer.Ordinal);

    // The SQL texts of one file; Class is empty when the text does not say it.
    internal static IEnumerable<Finding> Texts(string file, string source, IReadOnlySet<string> tenantTables)
    {
        var schemas = tenantTables.Select(table => table.Split('.')[0]).Append("iam").ToHashSet(StringComparer.Ordinal);
        foreach (Match match in Literal().Matches(source))
        {
            if (!match.Groups["text"].Success) continue;
            var tables = Tables(match.Value);
            // A sentence in small letters that names no table of ours.
            if (tables.Count == 0 || !tables.Any(table => table == "{" || schemas.Contains(table.Split('.')[0]))) continue;
            var found = !tables.Any(table => table == "{" || tenantTables.Contains(table)) ? "shared"
                : BindsEveryPart(match.Value, tenantTables) ? "tenant" : "";
            yield return new(file, ArchitectureSource.LineOf(source, match.Index), found, Short(match.Value));
        }
    }

    // The bulk writes of one file, each with the expression it ends.
    internal static IEnumerable<Finding> BulkWrites(string file, string code)
    {
        foreach (Match match in Bulk().Matches(code))
        {
            var expression = code[Start(code, match.Index)..match.Index];
            var found = BulkEveryTenant().IsMatch(expression) || GivesAway().IsMatch(Arguments(code, match.Index + match.Length)) ? "" : BindsBulk(expression) ? "tenant" : "";
            yield return new(file, ArchitectureSource.LineOf(code, match.Index), found, Short(expression));
        }
    }

    // Back to where the expression begins: the end of the statement before it, the => or the bracket it stands behind.
    private static int Start(string code, int index)
    {
        for (var depth = 0; index > 0; index--)
        {
            var c = code[index - 1];
            if (c is ')' or ']' or '}') depth++;
            else if (c is '(' or '[' or '{') { if (depth-- == 0) break; }
            else if (depth == 0 && (c == ';' || (c == '>' && index > 1 && code[index - 2] == '='))) break;
        }
        return index;
    }

    private static string Arguments(string code, int from)
    {
        var to = from;
        for (var depth = 0; to < code.Length; to++) if (code[to] == '(') depth++; else if (code[to] == ')' && depth-- == 0) break;
        return code[from..to];
    }

    // The first is an adapter's own method; the other two attach rows the same context read without tracking them, so the tenant they
    // carry is the stored one.
    private static readonly string[] TakenAsStoredFiles = ["src/MarketplaceHub.Infrastructure/Adapters/N11/N11Products.cs", "src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/OrderIngestionService.OrderLineAllocation.cs",
        "src/MarketplaceHub.Infrastructure/Persistence/StoredAttributeValues.cs"];

    [Fact]
    public void No_row_is_taken_for_a_stored_one_without_being_read() =>
        Assert.Equal(TakenAsStoredFiles, ArchitectureSource.Files("src").Where(x => TakenAsStored().IsMatch(x.Code)).Select(x => x.File).Order(StringComparer.Ordinal));

    private static string Short(string text)
    {
        var line = Regex.Replace(text, @"\s+", " ").Trim();
        return line.Length <= 160 ? line : line[..160] + "…";
    }

    private static IEnumerable<(string File, string Source)> Sources()
    {
        var root = TestRepository.Root();
        return ArchitectureSource.Files("src").Select(x => (x.File, File.ReadAllText(Path.Combine(root, x.File))));
    }

    [Fact]
    public void Every_raw_sql_text_is_bound_to_a_tenant_or_listed_with_its_reason()
    {
        var tables = TenantTables();
        Check([.. Sources().SelectMany(x => Texts(x.File, x.Source, tables))], RawSqlTenantInventory.Sql, "raw SQL text");
    }

    [Fact]
    public void Every_bulk_write_is_bound_to_a_tenant_or_listed_with_its_reason() =>
        Check([.. ArchitectureSource.Files("src").SelectMany(x => BulkWrites(x.File, x.Code))], RawSqlTenantInventory.Bulk, "bulk write");

    private void Check(List<Finding> found, IReadOnlyList<RawSqlTenantInventory.Entry> entries, string what)
    {
        output.WriteLine($"{found.Count} {what}s: " + string.Join(", ", found.GroupBy(x => x.Class.Length == 0 ? "listed" : x.Class).Select(x => $"{x.Key} {x.Count()}")));
        Assert.All(entries, entry => Assert.True(entry.Class is "tenant" or "id" or "all" or "shared" && entry.Count > 0 && entry.Why.Length > 20, $"{entry.File}: no class, count or reason"));
        var open = found.Where(x => x.Class.Length == 0).ToList();
        var ratchet = ArchitectureSource.Compare(open.GroupBy(x => x.File).ToDictionary(x => x.Key, x => x.Count(), StringComparer.Ordinal),
            entries.GroupBy(x => x.File).ToDictionary(x => x.Key, x => x.Sum(entry => entry.Count), StringComparer.Ordinal));
        var grown = ratchet.Grown.Select(x => x[..x.IndexOf(':', StringComparison.Ordinal)]).ToHashSet(StringComparer.Ordinal);
        ArchitectureSource.AssertNotGrown(ratchet, "RawSqlTenantInventory", $"a {what} that names no tenant. Compare its tenant table's \"TenantId\" with a value, or list it with its class and reason.", output,
            open.Where(x => grown.Contains(x.File)).Select(x => $"{x.File}:{x.Line} {x.Text}"));
    }

    [Theory]
    [InlineData("""var a = "SELECT 1 FROM sales.orders WHERE \"TenantId\" = @t";""", "tenant")]
    [InlineData("""var a = $"SELECT 1 FROM sales.orders o WHERE o.\"TenantId\" = {tenant}";""", "tenant")]
    [InlineData("""var a = "INSERT INTO sales.orders (\"Id\", \"TenantId\") SELECT 1";""", "tenant")]
    [InlineData("""var a = "SELECT 1 FROM sales.orders WHERE \"Id\" = @id";""", "")]
    [InlineData("""var a = "SELECT 1 FROM sales.orders o JOIN sales.order_lines l ON l.\"TenantId\" = o.\"TenantId\"";""", "")]
    [InlineData("""var a = $"SELECT 1 FROM sales.orders o WHERE ({tenantId}::uuid IS NULL OR o.\"TenantId\" = {tenantId})";""", "")]
    [InlineData("""var a = $"SELECT 1 FROM sales.orders o WHERE (CAST({tenantId} AS uuid) IS NULL OR o.\"TenantId\" = {tenantId})";""", "")]
    [InlineData("""var a = $"DELETE FROM {name}";""", "")]
    [InlineData("""var a = "SELECT 1 FROM iam.users";""", "shared")]
    [InlineData("""var a = "update sales.orders set \"Status\" = 'X' where \"Id\" = @id";""", "")]
    [InlineData("""var a = "UPDATE \"sales\".\"orders\" SET \"Status\" = 'X' WHERE \"Id\" = @id";""", "")]
    [InlineData("""var a = "DELETE FROM " + table + " WHERE \"Id\" = @id";""", "")]
    [InlineData("""var a = "UPDATE sales.orders SET \"TenantId\" = @t WHERE \"Id\" = @id";""", "")]
    [InlineData("""var a = "UPDATE sales.orders SET \"Status\" = 'X' WHERE \"TenantId\" = @t";""", "tenant")]
    [InlineData("""var a = "SELECT 1 FROM sales.orders WHERE \"TenantId\" = @t UNION ALL SELECT 1 FROM sales.order_lines";""", "")]
    [InlineData("""var a = "SELECT 1 FROM sales.orders WHERE \"TenantId\" = @t UNION ALL SELECT 1 FROM sales.order_lines WHERE \"TenantId\" = @t";""", "tenant")]
    [InlineData("""var a = "DELETE FROM sales.orders WHERE \"TenantId\" = @t OR \"Status\" = 'X'";""", "")]
    [InlineData("""var a = "DELETE FROM sales.orders WHERE \"TenantId\" = @t AND (\"Status\" = 'X' OR \"Status\" = 'Y')";""", "tenant")]
    [InlineData("""var a = "SELECT \"TenantId\" = @t FROM sales.orders";""", "")]
    [InlineData("""var a = "the answer came from trendyol.com";""", null)]
    [InlineData("""// "SELECT 1 FROM sales.orders" """, null)]
    [InlineData("""var a = "FROM the shop";""", null)]
    public void The_sql_scan_classes_each_shape(string line, string? expected) =>
        Assert.Equal(expected is null ? [] : [expected], Texts("x.cs", line, TenantTables()).Select(x => x.Class));

    [Theory]
    [InlineData("await db.Orders.Where(x => x.TenantId == tenantId && x.Id == id).ExecuteDeleteAsync(token);", "tenant")]
    [InlineData("await db.Orders.Where(x => tenants.Contains(x.TenantId)).ExecuteDeleteAsync(token);", "tenant")]
    [InlineData("var t = x.TenantId == y; await db.Orders.Where(x => x.Id == id).ExecuteDeleteAsync(token);", "")]
    [InlineData("await db.Orders.AcrossTenants(path).Where(x => x.TenantId == tenantId).ExecuteUpdateAsync(set => set);", "")]
    [InlineData("await db.Orders.Where(x => x.TenantId == tenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.TenantId, other));", "")]
    [InlineData("await db.Orders.Where(x => x.TenantId == tenantId || x.Id == id).ExecuteDeleteAsync(token);", "")]
    [InlineData("await db.Orders.Where(x => x.TenantId == tenantId && (x.Id == id || x.Id == other)).ExecuteDeleteAsync(token);", "tenant")]
    [InlineData("await db.Orders.Where(x => x.TenantId == x.TenantId).ExecuteDeleteAsync(token);", "")]
    [InlineData("await db.Orders.Where(x => db.Lines.Any(l => l.TenantId == x.TenantId)).ExecuteDeleteAsync(token);", "")]
    [InlineData("await db.Orders.Where(x => x.TenantId == job.TenantId).ExecuteDeleteAsync(token);", "tenant")]
    public void The_bulk_scan_classes_each_shape(string line, string expected) => Assert.Equal([expected], BulkWrites("x.cs", line).Select(x => x.Class));
}
