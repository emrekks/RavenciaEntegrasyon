using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// COD (11th score, item 10, 21 Dec 2026): the catch-all handlers under src/ only become fewer. Three counts, over the code only
// (ArchitectureSource: comments and strings do not count), Migrations left out:
//   catch (Exception   every handler of Exception, whatever its filter (the number the quality scores count);
//   broad              those whose filter names no exception type: no filter, or only `is not OperationCanceledException` and
//                      cancellation checks. A filter that tests a type positively (`when (e is JsonException or ...)`) or calls
//                      one of the type-reading predicates below is narrow;
//   bare catch         `catch { ... }`, as broad as catch (Exception) and never a way around the count.
// A new catch-all goes in only with a reason that survives review; top-level host loops and middleware that must never crash
// keep theirs and log. A handler around nothing but database work narrows to DatabaseFaults.IsStoreFault.
public sealed partial class BroadCatchRatchetTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly Dictionary<string, int> Baseline = new()
    {
        ["catch (Exception"] = 325, // 29 Dec 2026, +1: TenantDeletionService.TryAsync, see broad. Before, 28 Dec 2026, +1: SideRead.TryAsync, database faults and its own time limit: a request must not fail for a reading beside it. Before, 28 Dec 2026, +1: StoreClaims.AfterTestAsync, database faults only: EF wraps a timeout, so DbException alone let it fail a connection test
        ["broad"] = 115, // 29 Dec 2026, +1: TenantDeletionService.TryAsync, a workspace or a store of it that cannot be deleted must not hold up the others; it logs. Before, 27 Dec 2026, +1: TenantIsolationChecks.Counted, a check that only counts and must never fail the save or query it looks at
        ["bare catch"] = 20,
    };

    // Predicates that read the exception's type (or its inner exception's) and nothing else; a filter calling one is narrow.
    private static readonly string[] TypePredicates =
    [
        "DatabaseFaults.IsStoreFault", "SerializableWriteRetry.IsLockConflict", "SerializableWriteRetry.IsRetryable", "IsLockConflict(", "IsRetryable(",
        "IsLockTimeout(", "IsModelKeyRefusal(", "SaveConflict<", "IsDatabaseError(", "IsClaimRecordFault(", "LeaseWriteFault(",
    ];

    [Fact]
    public void Catch_all_handlers_only_become_fewer()
    {
        var found = new Dictionary<string, int> { ["catch (Exception"] = 0, ["broad"] = 0, ["bare catch"] = 0 };
        var broad = new List<string>();
        foreach (var (file, code) in ArchitectureSource.Files("src"))
        {
            foreach (Match match in CatchClause().Matches(code))
            {
                if (!match.Groups["type"].Success)
                {
                    found["bare catch"]++;
                    broad.Add($"{file}:{ArchitectureSource.LineOf(code, match.Index)} (bare catch)");
                    continue;
                }
                found["catch (Exception"]++;
                var filter = match.Groups["when"].Success ? Filter(code, match.Index + match.Length) : "";
                if (PositiveType().IsMatch(filter) || TypePredicates.Any(predicate => filter.Contains(predicate, StringComparison.Ordinal))) continue;
                found["broad"]++;
                broad.Add($"{file}:{ArchitectureSource.LineOf(code, match.Index)}");
            }
        }
        output.WriteLine(string.Join(", ", found.Select(x => $"{x.Key}: {x.Value}")));
        ArchitectureSource.AssertNotGrown(ArchitectureSource.Compare(found, Baseline), nameof(BroadCatchRatchetTests),
            "a new handler catches every exception. Catch the types the code in the try block throws (DatabaseFaults.IsStoreFault for database work), "
            + "or let the exception go up to the job or host that logs it.", output, broad);
    }

    [Fact]
    public void The_scan_tells_a_narrow_filter_from_a_broad_one()
    {
        static (int All, int Broad) Count(string source)
        {
            var code = ArchitectureSource.Code(source);
            var all = 0;
            var broad = 0;
            foreach (Match match in CatchClause().Matches(code))
            {
                all++;
                var filter = match.Groups["when"].Success ? Filter(code, match.Index + match.Length) : "";
                if (!match.Groups["type"].Success || !PositiveType().IsMatch(filter) && !TypePredicates.Any(predicate => filter.Contains(predicate, StringComparison.Ordinal))) broad++;
            }
            return (all, broad);
        }

        Assert.Equal((1, 1), Count("try { } catch (Exception exception) when (exception is not OperationCanceledException) { }"));
        Assert.Equal((1, 0), Count("try { } catch (Exception exception) when (exception is JsonException or FormatException) { }"));
        Assert.Equal((1, 0), Count("try { } catch (Exception e)\n    when (DatabaseFaults.IsStoreFault(e) || e is OperationCanceledException) { }"));
        Assert.Equal((1, 1), Count("try { } catch { throw; }"));
        Assert.Equal((0, 0), Count("try { } catch (JsonException) { } // catch (Exception) in a comment\nvar text = \"catch (Exception)\";"));
    }

    // The filter's text: from after `when (` to its matching parenthesis.
    private static string Filter(string code, int start)
    {
        var depth = 1;
        var index = start;
        for (; index < code.Length && depth > 0; index++)
        {
            if (code[index] == '(') depth++;
            else if (code[index] == ')') depth--;
        }
        return code[start..Math.Max(start, index - 1)];
    }

    [GeneratedRegex(@"\bcatch\s*(?:(?<type>\(\s*(?:System\.)?Exception\b[^)]*\))|(?=\{))\s*(?<when>when\s*\()?")]
    private static partial Regex CatchClause();

    [GeneratedRegex(@"\bis\s+(?!not\b)[\w.]*Exception\b")]
    private static partial Regex PositiveType();
}
