using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// B14B-S02 (review 7 Dec 2026): raw SQL text is built from constants only; every value goes as a parameter. The review
// found no injection, but nothing kept a later change from interpolating a non-constant string into the text of
// ExecuteSqlRaw(Async), SqlQueryRaw, FromSqlRaw, a CommandText, CreateCommand(text) or a new NpgsqlCommand / NpgsqlBatchCommand. This scan of
// src/ (migrations aside) follows each such text back through literals, interpolation holes, concatenation, the ternary
// operator, the locals of the method that builds it (a parameter never counts), const and readonly fields of its file, constants and static readonly fields, and accepts it only when every piece is
// a literal or a constant. The few texts built from something else that the review read and found safe (table names from
// information_schema, column names from the EF model, the fixed rule texts of a class) are listed in Reviewed with the
// reason; a new one fails here until it is made constant (or parameterised), or reviewed and listed. The ExecuteSql /
// SqlQuery / FromSql / *Interpolated calls are not scanned: their holes become parameters; a FormattableStringFactory.Create
// format given to them is (its text goes as written).
public sealed partial class RawSqlArchitectureTests(Xunit.Abstractions.ITestOutputHelper output)
{
    // file (from the repository root, forward slashes) | the SQL argument as written, whitespace collapsed -> why it is safe.
    // Each was read in the 7 Dec 2026 review (B14B, table 3.1). Raise nothing here to get green: a new entry needs the same
    // reading, and a text that can be made constant is made constant instead.
    private static readonly Dictionary<string, string> Reviewed = new(StringComparer.Ordinal)
    {
        ["src/MarketplaceHub.Infrastructure/Persistence/OfferWriteModel.cs|SelectSql.Value"] =
            "column names read from the EF model of OfferWriteState (Columns), every value an @pN parameter",
        ["src/MarketplaceHub.Infrastructure/Persistence/OfferWriteModel.cs|UpsertSql.Value"] =
            "column names read from the EF model of OfferWriteState (Columns), every value an @pN parameter",
        ["src/MarketplaceHub.Infrastructure/Persistence/OfferWriteModel.cs|$\"\"\"INSERT INTO inventory.offer_write_states ({names}) VALUES ({values}) ON CONFLICT (\"OfferId\") DO NOTHING\"\"\""] =
            "column names read from the EF model of OfferWriteState, values @pN parameters",
        ["src/MarketplaceHub.Infrastructure/Persistence/OfferWriteModel.cs|settings"] =
            "SET LOCAL takes no parameters; the two holes are integers (milliseconds) computed from a TimeSpan setting",
        ["src/MarketplaceHub.Infrastructure/Persistence/OrphanedOperationalIssues.cs|rule.UpdateSql"] =
            "each rule's text is built from the class's own constant patterns; the tenant is @tenant, braces doubled for SqlQueryRaw",
        ["src/MarketplaceHub.Infrastructure/Persistence/PanelFactoryResetService.cs|used"] =
            "table and column from the class's fixed FileReferences list, the table quoted by Quote; the tenant is @tenant",
        ["src/MarketplaceHub.Infrastructure/Persistence/PanelFactoryResetService.cs|sql"] =
            "table names from information_schema or the class's FileReferences list, each quoted by Quote; tenant, job and ids are parameters",
        // P6 review (9 Dec 2026), when FormattableStringFactory.Create joined the scan.
        ["src/MarketplaceHub.Infrastructure/Persistence/OrderMicroExportRules.cs|StateSql"] =
            "static readonly text of MicroExportRule's fixed patterns and field/storefront lists (Letters, Field, Strings, Quoted over literals) and enum numbers; tenant {0} and state {1} are parameters",
        // PERF review (13 Dec 2026): the same text (StateText) with one constant condition more.
        ["src/MarketplaceHub.Infrastructure/Persistence/OrderMicroExportRules.cs|StateAmongSql"] =
            "StateSql's text (StateText) with the constant ' AND o.\"Id\" = ANY({2})'; tenant {0}, state {1} and the order ids {2} are parameters",
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductActivityService.cs|Escaped(sql)"] =
            "the branches and the search CTE (filter.With) are the class's constant texts; search, kinds and dates are parameters",
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductActivityService.cs|Escaped(countSql)"] =
            "the branches and the search CTE (filter.With) are the class's constant texts; search, kinds and dates are parameters",
        ["src/MarketplaceHub.Infrastructure/Persistence/TenantDeletionService.cs|$\"DELETE FROM {table.Name} WHERE {RowsOf(table)}\""] =
            "the table's name from the list embedded in the assembly (tenant-tables.txt), the condition one of RowsOf's three constants; the tenant is {0}, a parameter",
        ["src/MarketplaceHub.Infrastructure/Persistence/TenantDeletionService.cs|$\"SELECT EXISTS (SELECT 1 FROM {table.Name} WHERE {RowsOf(table)}) AS \\\"Value\\\"\""] =
            "as the deletion beside it: a name of the embedded list and one of three constant conditions; the tenant is {0}, a parameter",
        ["src/MarketplaceHub.Infrastructure/Adapters/SharedCircuitStore.cs|sql"] =
            "ExecuteAsync's text: every caller in the class passes a raw literal without holes; key, owner and times are parameters",
    };

    // SQL builders the review read: a call of one counts as constant, its arguments too when ArgumentsCount (then they must
    // be constant themselves).
    internal sealed record BuilderRule(bool ArgumentsCount, string Reason);

    private static readonly Dictionary<string, BuilderRule> Builders = new(StringComparer.Ordinal)
    {
        ["Escaped"] = new(true, "ProductActivityService.Escaped doubles the braces of its text for SqlQueryRaw's format pass"),
        ["SqlKey"] = new(true, "ProductModelLinks.SqlKey wraps the column expression it is given in constant SQL"),
        ["SqlKeySafe"] = new(true, "ProductModelLinks.SqlKeySafe wraps the column expression it is given in constant SQL"),
        ["LaneCaseSql"] = new(false, "QueueHealthService.LaneCaseSql: a CASE of integer priorities from the lane model; job types and lane names are parameters"),
        ["Quote"] = new(false, "PanelFactoryResetService.Quote: a table name from information_schema or the class's list, quoted with its quotes doubled"),
    };

    [Fact]
    public void Raw_sql_text_is_built_from_constants_and_parameters_only()
    {
        var root = TestRepository.Root();
        var files = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToDictionary(path => Path.GetRelativePath(root, path).Replace('\\', '/'), File.ReadAllText, StringComparer.Ordinal);
        var scan = new RawSqlScan(files);

        var sites = scan.Sites().ToList();
        Assert.True(sites.Count >= 40, $"The scan found only {sites.Count} raw SQL sites; it no longer sees the calls (the review counted 44).");
        var unreviewed = new List<string>();
        var reviewedSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var site in sites)
        {
            if (site.Problem is null) continue;
            if (Reviewed.ContainsKey(site.Key)) { reviewedSeen.Add(site.Key); continue; }
            unreviewed.Add($"{site.File}:{site.Line}: {site.Problem}\n    {site.Key}");
        }
        var gone = Reviewed.Keys.Where(key => !reviewedSeen.Contains(key)).ToList();
        Assert.True(gone.Count == 0, "Reviewed entry that no raw SQL site needs any more (remove it):\n" + string.Join("\n", gone));
        output.WriteLine($"{sites.Count} raw SQL sites, {sites.Count(site => site.Problem is null)} built from constants only, {reviewedSeen.Count} reviewed.");
        Assert.True(unreviewed.Count == 0, "Raw SQL text built from something that is not a constant (make it a constant or a parameter):\n" + string.Join("\n", unreviewed));
    }

    // The scan itself: a seeded violation of each kind is found, and the safe shapes are not.
    [Theory]
    [InlineData("""db.Database.ExecuteSqlRawAsync($"DELETE FROM t WHERE x = '{input}'", ct);""")]
    [InlineData("""db.Database.ExecuteSqlRaw("DELETE FROM t WHERE x = '" + input + "'");""")]
    [InlineData("""var sql = $"SELECT * FROM {table}"; await db.Database.SqlQueryRaw<int>(sql).ToListAsync();""")]
    [InlineData("""db.Products.FromSqlRaw($"SELECT * FROM catalog.products WHERE \"Title\" = '{request.Title}'");""")]
    [InlineData("""command.CommandText = "SELECT " + column + " FROM t";""")]
    [InlineData(""""await using var command = new NpgsqlCommand($$"""SELECT {{name}}""", connection);"""")]
    [InlineData("""var command = new NpgsqlBatchCommand(flag ? "SELECT 1" : text);""")]
    [InlineData("""string text = "SELECT 1"; text += user; db.Database.ExecuteSqlRaw(text);""")]
    [InlineData("""db.Database.ExecuteSqlRaw(Build(name));""")]
    [InlineData("""await using var command = dataSource.CreateCommand("SELECT " + column);""")]
    [InlineData("""var command = new NpgsqlCommand { Connection = connection, CommandText = "SELECT " + column };""")]
    [InlineData("""db.Database.SqlQuery<int>(FormattableStringFactory.Create($"SELECT {column} FROM t WHERE x = {{0}}", input));""")]
    [InlineData("""var sql = "SELECT 1 FROM " + table; db.Database.SqlQuery<int>(System.Runtime.CompilerServices.FormattableStringFactory.Create(sql, input));""")]
    public void A_seeded_violation_is_found(string source)
    {
        var scan = new RawSqlScan(new Dictionary<string, string> { ["src/Seeded.cs"] = $"class Seeded {{ void M() {{ {source} }} }}" });
        var site = Assert.Single(scan.Sites());
        Assert.NotNull(site.Problem);
    }

    [Theory]
    [InlineData("""db.Database.ExecuteSqlRawAsync("DELETE FROM t WHERE x = @x", new NpgsqlParameter("x", input));""")]
    [InlineData("""db.Database.ExecuteSqlRawAsync($"DELETE FROM t WHERE x = @x LIMIT {BatchSize}", ct); const int BatchSize = 500;""")]
    [InlineData(""""private const string Table = "catalog.products"; void N() { db.Database.SqlQueryRaw<int>($$"""SELECT 1 FROM {{Table}} WHERE "Id" = @id""", p); }"""")]
    [InlineData("""private static readonly string Sql = "SELECT " + Columns; private const string Columns = "a, b"; void N() { db.Database.SqlQueryRaw<int>(Sql); }""")]
    [InlineData("""var sql = flag ? "SELECT 1" : "SELECT 2"; sql += " LIMIT 1"; db.Database.ExecuteSqlRaw(sql);""")]
    [InlineData("""command.CommandText = @"SELECT pg_try_advisory_lock(@key)";""")]
    [InlineData("""db.Database.ExecuteSqlRaw($"SELECT {nameof(Seeded)}, {42}");""")]
    [InlineData("""await using var command = dataSource.CreateCommand("SELECT 1");""")]
    [InlineData("""var command = new NpgsqlCommand { CommandText = "SELECT 1", Connection = connection };""")]
    [InlineData("""db.Database.SqlQuery<int>(FormattableStringFactory.Create("SELECT 1 FROM t WHERE x = {0}", input));""")]
    public void A_text_of_constants_is_accepted(string source)
    {
        var scan = new RawSqlScan(new Dictionary<string, string> { ["src/Seeded.cs"] = $"class Seeded {{ void M() {{ {source} }} }}" });
        var site = Assert.Single(scan.Sites());
        Assert.Null(site.Problem);
    }

    // Names are resolved in the method that builds the SQL: a parameter is never a constant, even when another method of the
    // file gives a local of the same name a constant; a local of another method does not count either.
    [Theory]
    [InlineData("""class Seeded { void Run(string sql) { db.Database.ExecuteSqlRaw(sql); } void Other() { var sql = "SELECT 1"; } }""")]
    [InlineData("""class Seeded { Task Run(string sql) => db.Database.ExecuteSqlRawAsync(sql); void Other() { const string sql = "SELECT 1"; } }""")]
    [InlineData("""class Seeded { void Run(string table) { db.Database.ExecuteSqlRaw($"SELECT 1 FROM {table}"); } void Other() { var table = "t"; } }""")]
    [InlineData("""class Seeded { void Run() { db.Database.ExecuteSqlRaw(sql); } void Other() { var sql = "SELECT 1"; } }""")]
    [InlineData("""class Seeded { private string sql = "SELECT 1"; void Run() { db.Database.ExecuteSqlRaw(sql); } }""")]
    public void A_name_is_resolved_in_its_method(string source)
    {
        var site = Assert.Single(new RawSqlScan(new Dictionary<string, string> { ["src/Seeded.cs"] = source }).Sites());
        Assert.NotNull(site.Problem);
    }

    [Theory]
    [InlineData("""class Seeded { private const string Sql = "SELECT 1"; void Run(string other) { db.Database.ExecuteSqlRaw(Sql); } }""")]
    [InlineData("""class Seeded { void Run(int sqlCount) { var sql = "SELECT 1"; db.Database.ExecuteSqlRaw(sql); } void Other(string sql) { } }""")]
    [InlineData("""class Seeded { private static readonly string Sql = "SELECT 1"; Task Run(string x) => db.Database.ExecuteSqlRawAsync(Sql); }""")]
    public void A_constant_named_in_its_method_is_accepted(string source)
    {
        var site = Assert.Single(new RawSqlScan(new Dictionary<string, string> { ["src/Seeded.cs"] = source }).Sites());
        Assert.Null(site.Problem);
    }

    internal sealed record Site(string File, int Line, string Key, string? Problem);

    // A text-level reader of C# just good enough for this rule: literals of every kind (regular, verbatim, raw, interpolated
    // with any number of $), comments, char literals and brackets are told apart; a piece it cannot follow is a problem.
    internal sealed partial class RawSqlScan
    {
        private readonly IReadOnlyDictionary<string, string> files;
        private readonly HashSet<string> constants = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> readonlyFields = new(StringComparer.Ordinal);

        public RawSqlScan(IReadOnlyDictionary<string, string> files)
        {
            this.files = files;
            foreach (var text in files.Values.Select(StripComments))
            {
                foreach (Match match in ConstantDeclaration().Matches(text)) constants.Add(match.Groups[1].Value);
                foreach (Match match in ReadonlyDeclaration().Matches(text))
                {
                    var start = match.Index + match.Length;
                    var expression = ReadUntil(text, start, ';');
                    if (!readonlyFields.TryGetValue(match.Groups[1].Value, out var list)) readonlyFields[match.Groups[1].Value] = list = [];
                    list.Add(expression);
                }
            }
        }

        [GeneratedRegex(@"\bconst\s+(?:string|int|long|short|char|bool|decimal|double)\s+([A-Za-z_]\w*)\s*=")]
        private static partial Regex ConstantDeclaration();

        [GeneratedRegex(@"\bstatic\s+readonly\s+(?:string|Lazy<string>)\s+([A-Za-z_]\w*)\s*=")]
        private static partial Regex ReadonlyDeclaration();

        // ExecuteSqlRaw(Async), SqlQueryRaw<T>, FromSqlRaw, new NpgsqlCommand / NpgsqlBatchCommand, CreateCommand(text) and the format of
        // FormattableStringFactory.Create (its text goes to SqlQuery / ExecuteSql as written, only its {N} become
        // parameters): the first argument.
        [GeneratedRegex(@"\b(?:ExecuteSqlRaw(?:Async)?|FromSqlRaw|SqlQueryRaw\s*<[^>()]*>|FormattableStringFactory\s*\.\s*Create|\.\s*CreateCommand|new\s+(?:Npgsql\.)?Npgsql(?:Batch)?Command)\s*\(")]
        private static partial Regex RawCall();

        [GeneratedRegex(@"\.CommandText\s*=(?!=)")]
        private static partial Regex CommandTextAssignment();

        // CommandText set in an object initializer.
        [GeneratedRegex(@"[{,]\s*CommandText\s*=(?!=)")]
        private static partial Regex CommandTextMember();

        [GeneratedRegex(@"^@?[A-Za-z_]\w*(?:\s*\.\s*[A-Za-z_]\w*)*$")]
        private static partial Regex Name();

        [GeneratedRegex(@"^\d[\d_]*(?:\.\d+)?[mMdDfFlLuU]*$")]
        private static partial Regex Number();

        [GeneratedRegex(@"^nameof\s*\(")]
        private static partial Regex NameOf();

        public IEnumerable<Site> Sites()
        {
            foreach (var (file, raw) in files.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                var text = StripComments(raw);
                foreach (Match match in RawCall().Matches(text))
                {
                    var argument = ReadArgument(text, match.Index + match.Length);
                    if (argument.Length == 0) continue;
                    yield return Check(file, text, match.Index, argument);
                }
                foreach (Match match in CommandTextAssignment().Matches(text))
                    yield return Check(file, text, match.Index, ReadUntil(text, match.Index + match.Length, ';'));
                foreach (Match match in CommandTextMember().Matches(text))
                    yield return Check(file, text, match.Index, ReadMember(text, match.Index + match.Length));
            }
        }

        private Site Check(string file, string text, int at, string argument)
        {
            var line = text.AsSpan(0, at).Count('\n') + 1;
            return new(file, line, $"{file}|{Collapse(argument)}", Problem(argument, ScopeAt(text, at), 0));
        }

        private static string Collapse(string value) => Regex.Replace(value.Trim(), @"\s+", " ");

        // Null when the expression is built of literals and constants only; else what could not be followed.
        private string? Problem(string expression, Scope scope, int depth)
        {
            var e = expression.Trim();
            while (e.StartsWith('(') && Matching(e, 0) == e.Length - 1) e = e[1..^1].Trim();
            if (depth > 12) return $"too deep to follow: {Collapse(e)}";
            if (e.Length == 0) return "empty";

            var ternary = TopLevelTernary(e);
            if (ternary is { } parts) return Problem(parts.WhenTrue, scope, depth + 1) ?? Problem(parts.WhenFalse, scope, depth + 1);
            var sum = SplitTopLevel(e, '+');
            if (sum.Count > 1)
            {
                foreach (var part in sum)
                    if (Problem(part, scope, depth + 1) is { } problem) return problem;
                return null;
            }

            if (Literal.TryRead(e, 0, out var literal) && literal.End == e.Length)
            {
                foreach (var hole in literal.Holes)
                    if (HoleProblem(hole, scope, depth + 1) is { } problem) return problem;
                return null;
            }
            if (e is "string.Empty" or "String.Empty" || Number().IsMatch(e) || NameOf().IsMatch(e) && Matching(e, e.IndexOf('(')) == e.Length - 1) return null;
            if (Builder(e) is { } builder)
            {
                if (!builder.Rule.ArgumentsCount) return null;
                foreach (var argument in SplitTopLevel(builder.Arguments, ','))
                    if (Problem(argument, scope, depth + 1) is { } problem) return $"{builder.Name}: {problem}";
                return null;
            }
            if (Name().IsMatch(e)) return NameProblem(Regex.Replace(e, @"\s+", ""), scope, depth);
            return $"not a literal or a constant: {Collapse(e)}";
        }

        // A call of a reviewed SQL builder (Builders), with its name and its argument list.
        private static (string Name, BuilderRule Rule, string Arguments)? Builder(string expression)
        {
            var open = expression.IndexOf('(');
            if (open <= 0 || Matching(expression, open) != expression.Length - 1) return null;
            var name = expression[..open].Trim().Split('.')[^1];
            return Builders.TryGetValue(name, out var rule) ? (name, rule, expression[(open + 1)..^1]) : null;
        }

        private string? HoleProblem(string hole, Scope scope, int depth)
        {
            // {value,alignment:format}: only the value counts.
            var cut = FirstTopLevel(hole, ':', ',');
            return Problem(cut < 0 ? hole : hole[..cut], scope, depth);
        }

        private string? NameProblem(string name, Scope scope, int depth)
        {
            var segments = name.TrimStart('@').Split('.');
            var lazy = segments.Length == 2 && segments[1] == "Value";
            var last = lazy ? segments[0] : segments[^1];
            if (segments.Length == 1 || lazy)
            {
                // A parameter of the enclosing method is whatever its caller passes: never a constant.
                if (scope.Parameters.Contains(last)) return $"{name} is a parameter";
                // A local of the enclosing method: every value it is given there must be constant ("+=" too).
                if (scope.Body is { } body && Assignments(body, last) is { Count: > 0 } locals)
                {
                    foreach (var assignment in locals)
                        if (Problem(Unlazy(ReadUntil(body, assignment.Index + assignment.Length, ';')), scope, depth + 1) is { } problem) return $"{name}: {problem}";
                    return null;
                }
                // A field or a constant of this file, declared const or readonly; its initializer is read outside any method.
                var fields = FieldDeclaration(last).Matches(scope.FileText).Cast<Match>().ToList();
                if (fields.Count > 0)
                {
                    var outside = scope with { Body = null, Parameters = NoParameters };
                    foreach (var field in fields)
                        if (Problem(Unlazy(ReadUntil(scope.FileText, field.Index + field.Length, ';')), outside, depth + 1) is { } problem) return $"{name}: {problem}";
                    return null;
                }
            }
            // Another file's constant (Type.Name or a static using): a compile-time constant wherever it is.
            if (constants.Contains(last)) return null;
            if (readonlyFields.TryGetValue(last, out var initializers))
            {
                var outside = scope with { Body = null, Parameters = NoParameters };
                foreach (var initializer in initializers)
                    if (Problem(Unlazy(initializer), outside, depth + 1) is { } problem) return $"{name}: {problem}";
                return null;
            }
            return $"{name} is not a constant";
        }

        private static readonly IReadOnlySet<string> NoParameters = new HashSet<string>(StringComparer.Ordinal);

        // What a name means where the SQL is built: the file, the enclosing method's body (null outside any method) and the
        // names of its parameters (of a local function or a lambda block too).
        internal sealed record Scope(string FileText, string? Body, IReadOnlySet<string> Parameters);

        private static List<Match> Assignments(string text, string name) =>
            Regex.Matches(text, $@"(?<![\w.])@?{Regex.Escape(name)}\s*(\+?=)(?![=>])").Cast<Match>().ToList();

        private static Regex FieldDeclaration(string name) =>
            new($@"\b(?:const|readonly)\s+[\w<>?,.\[\] ]+?\s@?{Regex.Escape(name)}\s*=(?![=>])");

        private static readonly HashSet<string> ControlWords = new(StringComparer.Ordinal) { "if", "for", "foreach", "while", "switch", "using", "lock", "catch", "fixed", "else", "try", "do", "finally", "return", "await" };

        // The member (method, constructor, accessor, local function's outer method) that holds position at.
        private static Scope ScopeAt(string text, int at)
        {
            var blocks = Blocks(text).Where(block => block.Open < at && at < block.Close).OrderBy(block => block.Open).ToList();
            var parameters = new HashSet<string>(StringComparer.Ordinal);
            string? body = null;
            for (var index = 0; index < blocks.Count; index++)
            {
                var header = Header(text, blocks[index].Open);
                if (TypeHeader().IsMatch(header)) continue;
                // The first block below the type is the member; inner blocks with a parameter list (local functions, lambdas)
                // add their parameters.
                body ??= text[blocks[index].Open..(blocks[index].Close + 1)];
                foreach (var parameter in ParameterNames(header)) parameters.Add(parameter);
            }
            if (body is null)
            {
                // An expression-bodied member: from the end of the previous member to the next ";" at this level.
                var start = at;
                while (start > 0 && text[start - 1] is not (';' or '{' or '}')) start--;
                var end = ReadUntil(text, at, ';').Length + at;
                body = text[start..Math.Min(text.Length, end + 1)];
                var arrow = body.IndexOf("=>", StringComparison.Ordinal);
                if (arrow > 0) foreach (var parameter in ParameterNames(body[..arrow])) parameters.Add(parameter);
            }
            return new(text, body, parameters);
        }

        [GeneratedRegex(@"\b(?:class|struct|record|interface|namespace)\b")]
        private static partial Regex TypeHeader();

        // The text before a "{" back to the previous statement end.
        private static string Header(string text, int open)
        {
            var start = open;
            while (start > 0 && text[start - 1] is not (';' or '{' or '}')) start--;
            return text[start..open].Trim();
        }

        // The parameter names of a header that ends in a parameter list (optionally a where clause or a "=>").
        private static IEnumerable<string> ParameterNames(string header)
        {
            var trimmed = Regex.Replace(header.Trim(), @"\s+where\s.*$", "", RegexOptions.Singleline).TrimEnd();
            if (trimmed.EndsWith("=>", StringComparison.Ordinal)) trimmed = trimmed[..^2].TrimEnd();
            if (!trimmed.EndsWith(')')) yield break;
            var firstWord = Regex.Match(trimmed, @"^[A-Za-z_]\w*").Value;
            if (ControlWords.Contains(firstWord)) yield break;
            var close = trimmed.Length - 1;
            var depth = 0;
            var open = -1;
            for (var i = close; i >= 0; i--)
            {
                if (trimmed[i] == ')') depth++;
                else if (trimmed[i] == '(' && --depth == 0) { open = i; break; }
            }
            if (open < 0) yield break;
            foreach (var parameter in SplitTopLevel(trimmed[(open + 1)..close], ','))
            {
                var declaration = Regex.Replace(parameter, @"=.*$", "", RegexOptions.Singleline).Trim();
                var name = Regex.Match(declaration, @"@?([A-Za-z_]\w*)$");
                if (name.Success) yield return name.Groups[1].Value;
            }
        }

        // Every "{ … }" of the text outside literals and char literals, as its two positions.
        private static List<(int Open, int Close)> Blocks(string text)
        {
            var blocks = new List<(int, int)>();
            var open = new Stack<int>();
            for (var i = 0; i < text.Length;)
            {
                if (Literal.TryRead(text, i, out var literal)) { i = literal.End; continue; }
                if (text[i] == '\'') { i = CharLiteralEnd(text, i); continue; }
                if (text[i] == '{') open.Push(i);
                else if (text[i] == '}' && open.Count > 0) blocks.Add((open.Pop(), i));
                i++;
            }
            return blocks;
        }

        // Lazy<string>: new(() => text) / new Lazy<string>(() => text) counts as its text.
        private static string Unlazy(string initializer)
        {
            var value = initializer.Trim();
            var lambda = value.IndexOf("=>", StringComparison.Ordinal);
            return value.StartsWith("new", StringComparison.Ordinal) && lambda > 0 && value.EndsWith(')') ? value[(lambda + 2)..^1].Trim() : value;
        }

        // --- C# text helpers -------------------------------------------------------------------------------------------

        private static string StripComments(string text)
        {
            var builder = new StringBuilder(text.Length);
            for (var i = 0; i < text.Length;)
            {
                if (Literal.TryRead(text, i, out var literal)) { builder.Append(text, i, literal.End - i); i = literal.End; continue; }
                if (text[i] == '\'') { var end = CharLiteralEnd(text, i); builder.Append(text, i, end - i); i = end; continue; }
                if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '/') { while (i < text.Length && text[i] != '\n') i++; continue; }
                if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '*')
                {
                    var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    var stop = end < 0 ? text.Length : end + 2;
                    builder.Append(new string(text.AsSpan(i, stop - i).ToArray().Select(c => c == '\n' ? '\n' : ' ').ToArray()));
                    i = stop;
                    continue;
                }
                builder.Append(text[i]);
                i++;
            }
            return builder.ToString();
        }

        private static int CharLiteralEnd(string text, int i)
        {
            var j = i + 1;
            while (j < text.Length && text[j] != '\'' && text[j] != '\n') j += text[j] == '\\' ? 2 : 1;
            return Math.Min(text.Length, j + 1);
        }

        // Walks one balanced unit of code from i (a literal, a char, a bracket pair or a single character): its end.
        private static int Step(string text, int i)
        {
            if (Literal.TryRead(text, i, out var literal)) return literal.End;
            if (text[i] == '\'') return CharLiteralEnd(text, i);
            if (text[i] is '(' or '[' or '{') return Matching(text, i) + 1;
            return i + 1;
        }

        private static int Matching(string text, int open)
        {
            var close = text[open] switch { '(' => ')', '[' => ']', _ => '}' };
            for (var i = open + 1; i < text.Length;)
            {
                if (text[i] == close) return i;
                if (text[i] is ')' or ']' or '}') return text.Length - 1;
                i = Step(text, i);
            }
            return text.Length - 1;
        }

        // The first argument of a call whose "(" ends right before start.
        private static string ReadArgument(string text, int start)
        {
            for (var i = start; i < text.Length;)
            {
                if (text[i] is ',' or ')') return text[start..i];
                i = Step(text, i);
            }
            return text[start..];
        }

        private static string ReadMember(string text, int start)
        {
            for (var i = start; i < text.Length;)
            {
                if (text[i] is ',' or '}') return text[start..i];
                i = Step(text, i);
            }
            return text[start..];
        }

        private static string ReadUntil(string text, int start, char stop)
        {
            for (var i = start; i < text.Length;)
            {
                if (text[i] == stop || text[i] is ')' or '}' && stop == ';') return text[start..i];
                i = Step(text, i);
            }
            return text[start..];
        }

        private static int FirstTopLevel(string text, params char[] wanted)
        {
            for (var i = 0; i < text.Length;)
            {
                if (wanted.Contains(text[i]) && !(text[i] == ':' && i + 1 < text.Length && text[i + 1] == ':')) return i;
                i = Step(text, i);
            }
            return -1;
        }

        private static List<string> SplitTopLevel(string text, char separator)
        {
            var parts = new List<string>();
            var from = 0;
            for (var i = 0; i < text.Length;)
            {
                if (text[i] == separator && !(i + 1 < text.Length && text[i + 1] is '+' or '=') && !(i > 0 && text[i - 1] == '+'))
                {
                    parts.Add(text[from..i]);
                    from = i + 1;
                }
                i = Step(text, i);
            }
            parts.Add(text[from..]);
            return parts;
        }

        private static (string WhenTrue, string WhenFalse)? TopLevelTernary(string text)
        {
            var question = -1;
            for (var i = 0; i < text.Length;)
            {
                // "?." and "??" are not the ternary operator; a "?" right after a type name (string?) does not come here.
                if (text[i] == '?' && question < 0 && !(i + 1 < text.Length && text[i + 1] is '.' or '?' or '[') && !(i > 0 && text[i - 1] == '?')) question = i;
                else if (text[i] == ':' && question >= 0) return (text[(question + 1)..i], text[(i + 1)..]);
                i = Step(text, i);
            }
            return null;
        }

        internal readonly record struct Literal(int End, bool Interpolated, IReadOnlyList<string> Holes)
        {
            // A string literal starting at i: "..", @"..", """..""", $"..", $@"..", @$"..", $$"""..""" and so on.
            public static bool TryRead(string text, int i, out Literal literal)
            {
                literal = default;
                var j = i;
                var dollars = 0;
                var verbatim = false;
                while (j < text.Length && (text[j] == '$' || text[j] == '@'))
                {
                    if (text[j] == '$') dollars++; else verbatim = true;
                    j++;
                }
                if (j >= text.Length || text[j] != '"') return false;
                if (j > i && i > 0 && (char.IsLetterOrDigit(text[i - 1]) || text[i - 1] == '_')) return false;
                var quotes = 0;
                while (j + quotes < text.Length && text[j + quotes] == '"') quotes++;
                var holes = new List<string>();
                if (quotes >= 3)
                {
                    // Raw: ends at the same number of quotes; holes open with as many "{" as there are "$".
                    var k = j + quotes;
                    while (k < text.Length)
                    {
                        if (text[k] == '"')
                        {
                            var run = 0;
                            while (k + run < text.Length && text[k + run] == '"') run++;
                            if (run >= quotes) { literal = new(k + run, dollars > 0, holes); return true; }
                            k += run;
                            continue;
                        }
                        if (dollars > 0 && text[k] == '{')
                        {
                            var run = 0;
                            while (k + run < text.Length && text[k + run] == '{') run++;
                            if (run >= dollars)
                            {
                                var open = k + run - 1;
                                var close = HoleEnd(text, open + 1);
                                holes.Add(text[(open + 1)..close]);
                                k = close + dollars;
                                continue;
                            }
                            k += run;
                            continue;
                        }
                        k++;
                    }
                    literal = new(text.Length, dollars > 0, holes);
                    return true;
                }
                if (quotes == 2) { literal = new(j + 2, dollars > 0, holes); return true; }
                for (var k = j + 1; k < text.Length; k++)
                {
                    if (verbatim && text[k] == '"' && k + 1 < text.Length && text[k + 1] == '"') { k++; continue; }
                    if (!verbatim && text[k] == '\\') { k++; continue; }
                    if (text[k] == '"') { literal = new(k + 1, dollars > 0, holes); return true; }
                    if (dollars > 0 && text[k] == '{')
                    {
                        if (k + 1 < text.Length && text[k + 1] == '{') { k++; continue; }
                        var close = HoleEnd(text, k + 1);
                        holes.Add(text[(k + 1)..close]);
                        k = close;
                    }
                }
                literal = new(text.Length, dollars > 0, holes);
                return true;
            }

            // The "}" that closes a hole whose expression starts at start.
            private static int HoleEnd(string text, int start)
            {
                for (var i = start; i < text.Length;)
                {
                    if (text[i] == '}') return i;
                    i = Step(text, i);
                }
                return text.Length;
            }
        }
    }
}
