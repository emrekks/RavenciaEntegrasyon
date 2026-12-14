using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// ARC-002 (ReturnCardColumnsBefore / After): the Returns page counts, filters and pages its cards by three columns of a return claim
// (TabGroup, CardSplit, ApprovedAt) that follow from the claim, its lines and its approvals. The rule stays at save time: it reads the
// claim's other lines and decisions from the database, and a save of a line or a decision alone must not load, track or version the
// claim (the step after the write writes it outside the tracker), so moving it to the writers would change rows
// (ReturnCardColumnsSaveRowsPostgreSqlTests pins them). What keeps a writer from skipping it silently:
//   - one door writes the columns: ReturnCardColumns (no other file assigns, initialises, SetProperty-s or SQL-updates them);
//   - AppDbContext hands every save to the door's two steps, once each, and reads no return entry itself;
//   - the writes of claims, lines and decisions past the save are named (each deletes the claim with them, or is the repair);
//   - the repair that heals a step skipped by a failure outside a transaction stays wired (deploy and worker).
public sealed partial class ReturnCardColumnsDoorArchitectureTests
{
    private const string P = "src/MarketplaceHub.Infrastructure/Persistence/";
    private const string Context = P + "AppDbContext.cs";
    private const string Door = P + "ReturnCardColumns.cs";
    private const string Columns = "TabGroup|CardSplit|ApprovedAt";

    private static readonly HashSet<string> ReturnTables = new(StringComparer.Ordinal)
    {
        "ReturnClaim", "ReturnLine", "ReturnDecision", "sales.return_claims", "sales.return_lines", "sales.return_decisions",
    };

    // The writes of claims, lines or decisions that pass the save, and why the columns need no step there.
    private static readonly Dictionary<string, string> BulkWriters = new(StringComparer.Ordinal)
    {
        [P + "CancelledReturnClaimCleanup.cs"] = "deletes a cancelled claim with its lines and decisions: no claim is left to carry columns",
        [P + "OperationalDataMaintenanceService.cs"] = "the data-clearing passes delete claims, lines and decisions together",
        [Door] = "the repair itself (RefreshAsync's conditional update of the columns)",
    };

    [GeneratedRegex(@"\.\s*(?:" + Columns + @")\s*(?:=(?![=>])|\?\?=)")]
    private static partial Regex ColumnAssignment();

    // A SetProperty of a column, or an entry's column given a value (the model configuration's Property(x => x.TabGroup) only maps it).
    [GeneratedRegex(@"\bSetProperty\s*\(\s*\w+\s*=>\s*\w+\s*\.\s*(?:" + Columns + @")\b|\bProperty\s*\(\s*(?:\w+\s*=>\s*\w+\s*\.\s*(?:" + Columns + @")|nameof\s*\(\s*ReturnClaim\s*\.\s*(?:" + Columns + @")\s*\))\s*\)\s*\.\s*CurrentValue\s*=(?!=)")]
    private static partial Regex ColumnProperty();

    [GeneratedRegex(@"\bnew\s+(?:[\w.]+\.)?ReturnClaim\s*(?:\(\s*\))?\s*\{")]
    private static partial Regex ClaimInitializer();

    [GeneratedRegex(@"(?<![\w.])(?:" + Columns + @")\s*=(?![=>])")]
    private static partial Regex InitializedColumn();

    [GeneratedRegex(@"\bUPDATE\s+(?:ONLY\s+)?""?sales""?\.""?return_claims""?[^;]*\\?""(?:" + Columns + @")\\?""\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex SqlColumnWrite();

    [GeneratedRegex(@"\bReturnCardColumns\s*\.\s*Settle(?<step>Before|After)SaveAsync\s*\(")]
    private static partial Regex SettleCall();

    // The places outside the door that write a card column (code, or the raw text for SQL).
    internal static List<string> ColumnWriters(IEnumerable<(string File, string Text)> sources)
    {
        var found = new List<string>();
        foreach (var (file, text) in sources.Where(x => x.File != Door))
        {
            var code = ArchitectureSource.Code(text);
            if (ColumnAssignment().IsMatch(code) || ColumnProperty().IsMatch(code) || SqlColumnWrite().IsMatch(text)) found.Add(file);
            else
                foreach (Match match in ClaimInitializer().Matches(code))
                {
                    var open = match.Index + match.Length - 1;
                    if (!InitializedColumn().IsMatch(code[(open + 1)..ArchitectureSource.Closing(code, open)])) continue;
                    found.Add(file);
                    break;
                }
        }
        return found;
    }

    internal static List<string> ReturnBulkWriters(IEnumerable<(string File, string Text)> sources) =>
        [.. HookedTableBulkWriteArchitectureTests.Bypasses(sources, HookedTableBulkWriteArchitectureTests.RepositoryHooks(), HookedTableBulkWriteArchitectureTests.DbSets(),
                HookedTableBulkWriteArchitectureTests.Tables())
            .Counts.Keys.Where(key => ReturnTables.Contains(key[(key.IndexOf('|', StringComparison.Ordinal) + 1)..]))
            .Select(key => key[..key.IndexOf('|', StringComparison.Ordinal)]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    [Fact]
    public void Only_the_door_writes_the_card_columns()
    {
        var offenders = ColumnWriters(HookedTableBulkWriteArchitectureTests.Sources());
        Assert.True(offenders.Count == 0,
            $"TabGroup, CardSplit and ApprovedAt of a return claim are written only by ReturnCardColumns (the save's steps and the repair): {string.Join(", ", offenders)}");
    }

    [Fact]
    public void Every_save_goes_through_both_steps_of_the_door_once()
    {
        var sources = ArchitectureSource.Files("src").ToList();
        var context = sources.Single(x => x.File == Context).Code;
        Assert.Equal(["Before", "After"], SettleCall().Matches(context).Select(x => x.Groups["step"].Value));
        Assert.DoesNotMatch(@"\bEntries\s*<\s*Return(?:Claim|Line|Decision)\s*>", context);
        Assert.DoesNotMatch(@"\bReturnCardColumns\s*\.\s*(?:BeforeSaveAsync|AfterSaveAsync|GuardAsync)\b", context);
        // No other code runs a step on its own: a step outside SaveChanges would write columns no save asked for.
        Assert.Equal([Context], sources.Where(x => SettleCall().IsMatch(x.Code)).Select(x => x.File));
        // The guard stays the steps' own: inside a transaction a failure fails the save, outside one it is logged and repaired.
        var door = sources.Single(x => x.File == Door).Code;
        Assert.Matches(@"private\s+static\s+async\s+Task<T>\s+GuardAsync<T>", door);
        Assert.Matches(@"SettleBeforeSaveAsync[^;]*GuardAsync[^;]*BeforeSaveAsync\(db, cancellationToken\)", door);
        Assert.Matches(@"SettleAfterSaveAsync[^;]*GuardAsync[^;]*AfterSaveAsync\(db, claims, cancellationToken\)", door);
    }

    [Fact]
    public void The_writes_of_claims_lines_and_decisions_past_the_save_are_named()
    {
        Assert.Equal(BulkWriters.Keys.Order(StringComparer.Ordinal), ReturnBulkWriters(HookedTableBulkWriteArchitectureTests.Sources()));
    }

    [Fact]
    public void The_repair_of_a_skipped_step_stays_wired()
    {
        var code = ArchitectureSource.Files("src").ToDictionary(x => x.File, x => x.Code, StringComparer.Ordinal);
        Assert.Matches(@"\bReturnCardColumns\s*\.\s*RepairAsync\s*\(", code[P + "DatabaseMigrator.cs"]);
        Assert.Matches(@"\bReturnCardColumns\s*\.\s*RepairAsync\s*\(", code["src/MarketplaceHub.Worker/WorkerUpkeepLoops.cs"]);
        Assert.Matches(@"\bRunReturnCardColumnsRepairAsync\b", code["src/MarketplaceHub.Worker/Worker.Leadership.cs"]);
    }

    [Theory]
    [InlineData("claim.TabGroup = \"APPROVED\";", true)]
    [InlineData("row.CardSplit ??= false;", true)]
    [InlineData("await db.ReturnClaims.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.ApprovedAt, at));", true)]
    [InlineData("db.Entry(claim).Property(x => x.TabGroup).CurrentValue = null;", true)]
    [InlineData("var claim = new ReturnClaim { ExternalClaimId = \"x\", RawStatus = \"y\", CardSplit = true };", true)]
    [InlineData("await db.Database.ExecuteSqlRawAsync(\"UPDATE sales.return_claims SET \\\"TabGroup\\\" = NULL\");", true)]
    // Reading the columns, comparing them, or naming them in a projection writes nothing.
    [InlineData("var tab = claim.TabGroup; if (claim.CardSplit == true) { }", false)]
    [InlineData("var row = new { ApprovedAt = claim.TabGroup != null ? claim.ApprovedAt : null };", false)]
    [InlineData("var claim = new ReturnClaim { ExternalClaimId = \"x\", RawStatus = \"y\" };", false)]
    [InlineData("entity.Property(x => x.TabGroup).HasMaxLength(32);", false)]
    // A comment is no write.
    [InlineData("// claim.TabGroup = \"APPROVED\";", false)]
    public void The_guard_finds_a_card_column_written_outside_the_door(string code, bool writes)
    {
        Assert.Equal(writes ? ["src/Example.cs"] : [], ColumnWriters([("src/Example.cs", code)]));
        Assert.Empty(ColumnWriters([(Door, code)]));
    }
}
