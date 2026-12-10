using System.Reflection;
using System.Text.RegularExpressions;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// ARC-002 (big job 7 phase F0), second guard: SaveHooksArchitectureTests pins the list of steps and the order SaveChangesAsync calls
// them in. This one reads the bodies statement by statement (no Roslyn in the test project: the scan blanks every
// `using (SaveHooks.Time(SaveHooks.<Step>, …)) <statement>` scope and looks at what is left):
//   1. no call is left outside a step scope except a short, named list of calls that are not hooks (the transaction's own
//      begin/commit, accepting the changes, the base class's transaction members and the savepoint bookkeeping that
//      SaveHooks.Pipeline lists as untimed steps): a hook called bare, outside its timing and its place in the list, fails;
//   2. what a scope wraps is the method its step's Source names in SaveHooks.Pipeline: a scope that is empty, wraps another call or
//      keeps the step's name over a moved body fails.
// The same scan runs over invented sources below, so the guard itself is proven to go red on each of the three shapes.
public sealed partial class SaveHookScopeArchitectureTests
{
    private const string Context = "src/MarketplaceHub.Infrastructure/Persistence/AppDbContext.cs";

    // Calls of the save path that are no hooks. Anything else outside a step scope fails.
    private static readonly HashSet<string> BareInSave = new(StringComparer.Ordinal)
    {
        "Database.BeginTransactionAsync", "owned.CommitAsync", "ChangeTracker.AcceptAllChanges",
    };

    // CommitHookTransaction: the base class's own members, and the bookkeeping of the two untimed steps (InvoiceProblemSavepoints, InvoiceProblemDrop).
    private static readonly HashSet<string> BareInCommit = new(StringComparer.Ordinal)
    {
        "base.Commit", "base.CommitAsync", "base.CreateSavepoint", "base.CreateSavepointAsync", "base.RollbackToSavepoint", "base.RollbackToSavepointAsync",
        "base.Rollback", "base.RollbackAsync", "base.Dispose", "base.DisposeAsync",
        "db.MarkInvoiceProblemSavepoint", "db.RollbackInvoiceProblemsTo", "db.DropPendingInvoiceProblems",
    };

    [GeneratedRegex(@"\busing\s*\(\s*SaveHooks\s*\.\s*Time\s*\(\s*SaveHooks\s*\.\s*(?<step>\w+)", RegexOptions.CultureInvariant)]
    private static partial Regex StepScope();

    [GeneratedRegex(@"(?<![\w.])(?<!\bnew\s+)(?<full>[A-Za-z_]\w*(?:\s*\??\.\s*[A-Za-z_]\w*)*)\s*(?:<[^<>;(){}]*>)?\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex Call();

    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "if", "while", "for", "foreach", "async", "switch", "using", "lock", "catch", "typeof", "nameof", "sizeof", "default", "checked", "unchecked", "when", "fixed", "return", "await", "throw", "is", "not", "and", "or",
    };

    private static readonly HashSet<string> BeforeACall = new(StringComparer.Ordinal) { "await", "return", "throw", "else", "case", "yield", "is", "not", "and", "or", "in", "when" };

    internal sealed record Scope(string Step, string Statement);

    internal sealed record Scan(List<Scope> Scopes, List<string> Bare);

    // The step scopes of a body (code form, see ArchitectureSource) and the calls left outside them, as written (Qualifier.Name).
    internal static Scan ScanBody(string code, IReadOnlySet<string> allowedBare)
    {
        var scopes = new List<Scope>();
        var chars = code.ToCharArray();
        foreach (Match match in StepScope().Matches(code))
        {
            var open = code.IndexOf('(', match.Index);
            var afterHeader = ArchitectureSource.Closing(code, open) + 1;
            var start = afterHeader;
            while (start < code.Length && char.IsWhiteSpace(code[start])) start++;
            var end = start < code.Length && code[start] == '{' ? ArchitectureSource.Closing(code, start) + 1 : StatementEnd(code, start);
            scopes.Add(new Scope(match.Groups["step"].Value, code[start..Math.Min(end, code.Length)]));
            for (var at = match.Index; at < Math.Min(end, code.Length); at++) if (chars[at] != '\n') chars[at] = ' ';
        }
        var rest = new string(chars);
        var bare = new List<string>();
        foreach (var (qualifier, name, index) in Calls(rest))
        {
            var full = qualifier.Length == 0 ? name : $"{qualifier}.{name}";
            if (qualifier.Length == 0 && (Keywords.Contains(name) || IsDeclaration(rest, index))) continue;
            if (!allowedBare.Contains(full)) bare.Add($"{full} (line {ArchitectureSource.LineOf(rest, index)})");
        }
        return new Scan(scopes, bare);
    }

    private static int StatementEnd(string code, int start)
    {
        var depth = 0;
        for (var at = start; at < code.Length; at++)
        {
            if (code[at] is '(' or '[' or '{') depth++;
            else if (code[at] is ')' or ']' or '}') depth--;
            else if (depth == 0 && code[at] == ';') return at + 1;
        }
        return code.Length;
    }

    private static IEnumerable<(string Qualifier, string Name, int Index)> Calls(string code)
    {
        foreach (Match match in Call().Matches(code))
        {
            var parts = Regex.Split(match.Groups["full"].Value, @"\s*\??\.\s*");
            yield return (string.Join('.', parts[..^1]), parts[^1], match.Index);
        }
    }

    // `public override Task RollbackAsync(…)`, `void M(…)`: a name after a type is a member being declared, not a call.
    private static bool IsDeclaration(string code, int index)
    {
        var before = code[..index].TrimEnd();
        var word = Regex.Match(before, @"(\w+)>?\??$");
        return word.Success && !BeforeACall.Contains(word.Groups[1].Value);
    }

    // The source tokens of a step: Type.Method pairs of its Source ("AppDbContext.X, Helper.Y, Plain" → (AppDbContext, X), (Helper, Y)).
    private static List<(string Type, string Method)> SourceMethods(SaveHookStep step) =>
        step.Source.Split(',').Select(x => x.Trim()).Where(x => x.Contains('.', StringComparison.Ordinal))
            .Select(x => (x[..x.LastIndexOf('.')], x[(x.LastIndexOf('.') + 1)..])).ToList();

    // True when the scoped statement calls a method the step's Source names (a call of the same name on the type the Source names, or
    // unqualified / on the context itself for the context's own members).
    internal static bool WrapsItsSource(Scope scope, SaveHookStep step)
    {
        var sources = SourceMethods(step);
        foreach (var (qualifier, name, _) in Calls(scope.Statement))
        {
            var owner = qualifier.Length == 0 ? "" : qualifier[(qualifier.LastIndexOf('.') + 1)..];
            if (sources.Any(x => x.Method == name && (owner.Length == 0 || owner == x.Type || x.Type is "AppDbContext" or "DbContext" or "CommitHookTransaction")))
                return true;
        }
        return false;
    }

    private static string ContextCode() => ArchitectureSource.Files("src").Single(x => x.File == Context).Code;

    private static string SaveChangesBody(string code)
    {
        var start = code.IndexOf("public override async Task<int> SaveChangesAsync(", StringComparison.Ordinal);
        Assert.True(start >= 0, "AppDbContext.SaveChangesAsync was renamed: point SaveHookScopeArchitectureTests at it.");
        var open = code.IndexOf('{', start);
        return code[open..(ArchitectureSource.Closing(code, open) + 1)];
    }

    private static string CommitClassBody(string code)
    {
        var start = code.IndexOf("private sealed class CommitHookTransaction(", StringComparison.Ordinal);
        Assert.True(start >= 0, "CommitHookTransaction was renamed: point SaveHookScopeArchitectureTests at it.");
        var open = code.IndexOf('{', ArchitectureSource.Closing(code, code.IndexOf('(', start)));
        return code[open..(ArchitectureSource.Closing(code, open) + 1)];
    }

    private static IEnumerable<(string Region, Scan Scan)> Regions()
    {
        var code = ContextCode();
        yield return ("SaveChangesAsync", ScanBody(SaveChangesBody(code), BareInSave));
        yield return ("CommitHookTransaction", ScanBody(CommitClassBody(code), BareInCommit));
    }

    [Fact]
    public void No_hook_call_of_the_save_path_runs_outside_its_step_scope()
    {
        foreach (var (region, scan) in Regions())
            Assert.True(scan.Bare.Count == 0,
                $"{region}: calls outside a `using (SaveHooks.Time(SaveHooks.<Step>, …))` scope that are not on the short list of non-hook calls:\n    {string.Join("\n    ", scan.Bare)}\n"
                + "Wrap the hook in a step of SaveHooks.Pipeline (and the test and the guide), or, if the call is no hook, add it to the allowed list of this test with the reason.");
        // Every allowed bare call is really there (a stale entry would let another call of that name hide).
        var seen = Calls(ContextCode()).Select(x => x.Qualifier.Length == 0 ? x.Name : $"{x.Qualifier}.{x.Name}").ToHashSet(StringComparer.Ordinal);
        Assert.All(BareInSave.Concat(BareInCommit), allowed => Assert.Contains(allowed, seen));
    }

    [Fact]
    public void Every_step_scope_wraps_the_method_its_source_names()
    {
        var pipeline = SaveHooks.Pipeline.ToDictionary(x => x.Name, StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var (region, scan) in Regions())
            foreach (var scope in scan.Scopes)
            {
                if (!pipeline.TryGetValue(scope.Step, out var step)) problems.Add($"{region}: {scope.Step} is not in SaveHooks.Pipeline");
                else if (!WrapsItsSource(scope, step)) problems.Add($"{region}: {scope.Step} wraps `{Regex.Replace(scope.Statement, @"\s+", " ").Trim()}` but its Source is \"{step.Source}\"");
            }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    // The synchronous save is only the delegation to the one asynchronous path, and nothing else overrides a save.
    [Fact]
    public void The_synchronous_save_is_the_delegation_and_no_other_save_is_overridden()
    {
        var code = ContextCode();
        var start = code.IndexOf("public override int SaveChanges(bool acceptAllChangesOnSuccess) =>", StringComparison.Ordinal);
        Assert.True(start >= 0, "AppDbContext.SaveChanges(bool) is no longer an expression-bodied delegation: it must stay one, or it gets its own scan.");
        var body = Regex.Replace(code[(code.IndexOf("=>", start, StringComparison.Ordinal) + 2)..code.IndexOf(';', start)], @"\s+", "");
        Assert.Equal("SaveChangesAsync(acceptAllChangesOnSuccess,CancellationToken.None).GetAwaiter().GetResult()", body);
        var declared = typeof(AppDbContext).GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Where(x => x.Name.StartsWith("SaveChanges", StringComparison.Ordinal)).Select(x => $"{x.Name}({string.Join(",", x.GetParameters().Select(p => p.ParameterType.Name))})")
            .Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["SaveChanges(Boolean)", "SaveChangesAsync(Boolean,CancellationToken)"], declared);
    }

    // The guard itself, on invented bodies: each of the three ways a hook leaves its scope goes red.
    private static Scan Invented(string body) => ScanBody(ArchitectureSource.Code(body), new HashSet<string>(StringComparer.Ordinal) { "Database.BeginTransactionAsync" });

    private static SaveHookStep Step(string source) => new("S", SaveHookPhase.BeforeSave, source, [], "Every save", "x");

    [Fact]
    public void The_scan_flags_a_hook_called_outside_its_scope()
    {
        var wrapped = Invented("{ using (SaveHooks.Time(SaveHooks.OrderBuyerType, this)) OrderBuyerTypes.Apply(ChangeTracker); await Database.BeginTransactionAsync(ct); }");
        Assert.Empty(wrapped.Bare);
        Assert.Equal("OrderBuyerType", Assert.Single(wrapped.Scopes).Step);
        // The same call with its scope taken off, bare, qualified or not, inside a branch or after an await.
        Assert.Single(Invented("{ OrderBuyerTypes.Apply(ChangeTracker); }").Bare);
        Assert.Single(Invented("{ ForgetGivenModelFields(); }").Bare);
        Assert.Single(Invented("{ if (models is not null) await ProductModelLinks.LockPendingModelsAsync(this, models, ct); }").Bare);
        Assert.Single(Invented("{ using (SaveHooks.Time(SaveHooks.A, this)) First(); Second(); }").Bare);
        // A declaration is no call, and a block scope covers everything in it.
        Assert.Empty(Invented("{ using (SaveHooks.Time(SaveHooks.A, this)) { try { First(); } finally { Second(); } } }").Bare);
        Assert.Empty(Invented("{ using (SaveHooks.Time(SaveHooks.A, this)) await Guard(this, async () => { await Inner(); return 0; }, 0); }").Bare);
    }

    [Fact]
    public void The_scan_flags_a_scope_that_wraps_the_wrong_call_or_nothing()
    {
        var right = Step("ProductModelLinks.Capture");
        Assert.True(WrapsItsSource(Assert.Single(Invented("{ using (SaveHooks.Time(SaveHooks.S, this)) models = ProductModelLinks.Capture(this); }").Scopes), right));
        // Another hook under this step's name, the same method name on another type, an empty scope, an empty block.
        Assert.False(WrapsItsSource(Assert.Single(Invented("{ using (SaveHooks.Time(SaveHooks.S, this)) OrderBuyerTypes.Apply(ChangeTracker); }").Scopes), right));
        Assert.False(WrapsItsSource(Assert.Single(Invented("{ using (SaveHooks.Time(SaveHooks.S, this)) Other.Capture(this); }").Scopes), right));
        Assert.False(WrapsItsSource(Assert.Single(Invented("{ using (SaveHooks.Time(SaveHooks.S, this)) ; }").Scopes), right));
        Assert.False(WrapsItsSource(Assert.Single(Invented("{ using (SaveHooks.Time(SaveHooks.S, this)) { } }").Scopes), right));
        // A step whose Source names a member of the context itself is wrapped by an unqualified call.
        Assert.True(WrapsItsSource(Assert.Single(Invented("{ using (SaveHooks.Time(SaveHooks.S, this)) TrackSyncCursorProgress(); }").Scopes), Step("AppDbContext.TrackSyncCursorProgress, SyncCursorProgressTracker")));
    }

    // The text this file scans, shown once so a failure can be read against it.
    [Fact]
    public void The_regions_are_found_and_hold_scopes()
    {
        var all = Regions().ToList();
        Assert.Equal(["SaveChangesAsync", "CommitHookTransaction"], all.Select(x => x.Region));
        var timed = SaveHooks.Pipeline.Where(x => x.Timed).Select(x => x.Name).Order(StringComparer.Ordinal).ToList();
        // Every timed step has exactly the scopes the two regions hold (the commit steps twice: Commit and CommitAsync).
        var scoped = all.SelectMany(x => x.Scan.Scopes).GroupBy(x => x.Step).ToDictionary(x => x.Key, x => x.Count(), StringComparer.Ordinal);
        Assert.Equal(timed, scoped.Keys.Order(StringComparer.Ordinal).ToList());
        Assert.All(scoped, x => Assert.Equal(SaveHooks.Pipeline.Single(s => s.Name == x.Key).Phase == SaveHookPhase.OnCommit ? 2 : 1, x.Value));
    }
}
