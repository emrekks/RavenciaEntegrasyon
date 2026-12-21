using System.Text.RegularExpressions;
using Xunit;
using Xunit.Abstractions;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// The measurement ("shadow") code of 9-11 Dec 2026 (the offer write shadow and mirror, the write-gate shadow until its exit on 19 Dec
// 2026, the tenant filter shadow, the save-hook time budgets) is code that measures and decides nothing; each family has an exit condition in
// docs/ISLEYIS-KILAVUZU.md, and those conditions were not enforced by anything (the audit of 11 Dec 2026 counted ~2,700 lines
// growing). This is the one table of those families: what each is for, where its exit condition stands in the guide, the date by
// which a person must look at it again. Three rules follow from it:
//   - a family more than seven days past its review date fails the build (it warns until then): either move to the next phase (and delete or evolve the code) or push the
//     date forward in ONE line of this table with the reason in DateReason; the date is a dated decision, never a silent default;
//   - the family's source lines may not grow over their count at the merge base with main (.claude/scripts/shadow-code-growth-gate.sh,
//     Validate's ops job; on main over the previous main): a deliberate rise names the family in a commit message line
//     `Shadow-code-growth: <id> <why>`. No ceiling is written here (until 20 Dec 2026 each family held a MaxLines number, and two
//     branches that changed the family's code conflicted over it); the gate reads the families and their files from this table;
//   - a src file whose name says Shadow or Mirror and that is in no family fails until it is added here (or named a permanent
//     feature in Permanent): new measurement code cannot start unlisted.
// The review dates are the dates the guide's own counters end (the owner's 3-day exit measurement of 11 Dec 2026: the offer
// mirror's and the write gates' on 13 Dec 2026, the tenant shadow's on 14 Dec) plus three days, so the build does not turn red the moment a counter ends.
public sealed class ShadowCodeRegistryArchitectureTests(ITestOutputHelper output)
{
    internal sealed record Family(string Id, string[] Files, string Purpose, string GuideSection, string Exit, DateOnly ReviewBy, string DateReason);

    private const string Persistence = "src/MarketplaceHub.Infrastructure/Persistence/";

    // The growth gate reads this table as text: `new("<id>",` alone on a line, the family's files on the next as one
    // [Persistence + "A.cs", ...] list (The_growth_gate_can_read_every_family_of_this_table holds the format).
    internal static readonly IReadOnlyList<Family> Families =
    [
        new("offer-write-shadow",
            [Persistence + "OfferWriteShadow.Measurement.cs", Persistence + "OfferWriteDiffMemory.cs"],
            "The offer write model's measurement only (integration.offer_write_shadow_diffs): the model's send decision held against the legacy rule "
            + "(LEGACY_SENT_SHADOW_IDLE, LEGACY_SETTLED_SHADOW_DUE, IDLE_ON_LEGACY, MODEL_DECISION), the results its fold met (overlap, out of order, unknown "
            + "after settle), the in-transaction write against LastSent* (MIRROR_DIVERGED), the seed against the legacy record and the deep read's verdicts; "
            + "decides nothing. The model itself (its writer, switches and decision read, the in-transaction write) is permanent code: OfferWriteModel*.cs",
            "2.11",
            "F4's first week (and three nights) read on live with no unexplained parting, then these rows, their memory and the table's writes are deleted",
            new DateOnly(2027, 1, 10), "Only measurement is left (20 Dec 2026): the model's writer, its switches and decision read and its in-transaction write moved "
            + "to OfferWriteModel.cs, OfferWriteModel.Decision.cs, OfferWriteModel.ReadVerify.cs, OfferWriteModel.InTransaction.cs and OfferWriteModelSave.cs; "
            + "the rows here measure F4's first week against the old rule (owner: \"Evet, göndermesin\", 19 Dec 2026)"),
        new("offer-write-mirror",
            [Persistence + "OfferWriteMirrorAudit.cs"],
            "The hourly scan that counts the lanes where the model's confirmed value and LastSent* (still the fold's source) differ; decides nothing. The "
            + "in-transaction write it checks is the model's own write path (OfferWriteModel.InTransaction.cs, OfferWriteModelSave.cs), permanent code",
            "2.11",
            "Both scan numbers 0 through F4's first week (and three nights), then the scan and its worker line are deleted",
            new DateOnly(2027, 1, 10), "Only the scan is left (20 Dec 2026): the in-transaction write moved to OfferWriteModel.InTransaction.cs and "
            + "OfferWriteModelSave.cs as the model's write path; the scan checks it through F4's first week (0 parted on live since 10 Dec 2026)"),
        new("tenant-filter-shadow",
            [Persistence + "TenantFilter*.cs"],
            "Reads the compiled query tree and counts the tenant-owned roots that carry no TenantId condition, classed by the known-paths list; changes and rejects nothing",
            "2.12",
            "F2 met: the global filter (TenantQueryFilter) is on by code default since 21 Dec 2026. Next: F5, contexts without a tenant scope fail closed "
            + "(nothing without an AcrossTenants mark); until then the shadow keeps naming the unscoped paths F2 lets through, then its counting goes and "
            + "its known-path list stays as the AcrossTenants registry",
            // 31 Dec 2026 -> 31 Jan 2027, 21 Dec 2026: exit met. The shadow had 0 unknown pairs in the api (90 summary lines) and the worker (267)
            // from 20 Dec 02:19Z to 21 Dec 06:45Z (journald, "Tenant filter shadow" lines; no "compiled without a TenantId condition" warning),
            // live has one tenant and no row of any of the 147 TenantId tables is null, empty or of another tenant; the owner said not to wait
            // for the formal window's end (23 Dec 12:01Z). F2 is switched on by code default; the date now gives F5 its first review.
            // 20 -> 24 Dec 2026, measured 17 Dec 2026 (journal of both processes 13 Dec 14:27Z - 17 Dec 18:20Z, "Tenant filter shadow" lines): the
            // 13 Dec pairs were reviewed (known paths or tenant conditions on main), but two newer pairs are still unknown: the worker's
            // IntegrationJob@StockDispatchOrigin.ReadAsync (7 warnings 16 Dec 18:57Z - 17 Dec 17:51Z, a job read by id without TenantId) and the
            // API's Brand@InventoryService.PreviewStockResendAsync (3 warnings 15-16 Dec, the brand join of the stock resend preview). The 3-day
            // clean window starts once both are fixed on live (earliest 18 Dec: 18-21 Dec), plus the three days the first dates gave. The same
            // change gives both reads their own tenant condition (StockDispatchOrigin.Job, StockResendCard.Query; no known-path entry).
            // 24 -> 31 Dec 2026: on 19 Dec 2026 the live worker logged the unknown pair PlatformConnection@JobFailureAlerts.RaiseAsync (the alert pass's
            // store read by id alone, which runs only when a new alert names a store), so the clean window restarts once its fix is live; the same
            // change gives that read and the other rarely run background reads found by a scan their tenant condition. The window ends at the
            // earliest on 23-24 Dec, plus the days to read it.
            new DateOnly(2027, 1, 31), "F2 on by code default since 21 Dec 2026 (0 unknown pairs in both processes since 20 Dec 02:19Z, one tenant on live); "
            + "the shadow now watches the unscoped paths F2 lets through until F5. Before: the clean window restarted after the 19 Dec fix of "
            + "PlatformConnection@JobFailureAlerts.RaiseAsync; 2 unknown pairs on 17 Dec 2026 (IntegrationJob@StockDispatchOrigin.ReadAsync, "
            + "Brand@InventoryService.PreviewStockResendAsync), fixed"),
        new("shared-reference-store",
            [Persistence + "SharedReferenceVerifier.cs"],
            "ARC-010: compares the shared reference store with every connection's own current lists, entry by entry (a daily worker pass, on by code default "
            + "since 19 Dec 2026, References:SharedStore:Verify); reads only and decides nothing. The store's writer (SharedReferenceStore.cs) and its brand "
            + "reader (SharedReferenceReads.cs, on by default since 20 Dec 2026, guarded per read) are the store itself and stay",
            "2.13",
            "Verify on in production and 0 lists different for at least one full read round (the weekly Trendyol brand read included), and the brand reads "
            + "served from the store for some days (Shared reference reads line); then the readers of the other kinds move, phase 4 stops the per-connection writes and "
            + "the verifier is deleted",
            // Kept 28 Dec 2026, 19 Dec 2026: Writes and Verify turned on by code default (live 0 shared rows until then, no copy or verifier line in 5 days);
            // the first verifier line comes 20 min after the deploy, the weekly Trendyol brand read (last 18 Dec 17:26Z) about 25 Dec.
            // 20 Dec 2026: Reads on by code default (first verifier pass 10:13Z: 969 lists, 0 different, 969 not in the store yet).
            new DateOnly(2026, 12, 28), "Writes and Verify on from 19 Dec 2026, Reads from 20 Dec; by 28 Dec the verifier lines of a week, one weekly brand read "
            + "and the read decisions show whether the old copies can go (0 different, reads from the store) or what differs"),
        new("save-hook-budgets",
            [Persistence + "SaveHookPolicies.cs"],
            "The failure-policy table and the per-step time budgets of SaveHooks.Pipeline; the budgets are start values, to be tightened by a week of live save_hook.duration readings",
            "6.11",
            "A week of live save_hook.duration is read and the budgets are tightened (owner step); the table stays, only the start budgets go",
            // 21 -> 28 Dec 2026, measured 17 Dec 2026: the histogram has no exporter on live, so the week (10-17 Dec) was read from the over-budget
            // warnings (at most one a minute per step, so a lower bound): API AppendOnlyGuard 27 (max 139 ms), DataChangeOutbox 1 (51 ms); worker
            // AppendOnlyGuard 63 (max 338 ms), InvoiceProblemCapture 6 (88 ms), DataChangeOutbox 2 (83 ms), IntegrationJobMetadataCheck 2 (97 ms),
            // all against 50 ms budgets. The start budgets are not loose for these steps, so "tighten" needs the owner's call first (raise
            // AppendOnlyGuard's, or find why it is slow).
            new DateOnly(2026, 12, 28), "Week 10-17 Dec 2026 read from the over-budget warnings (no histogram exporter on live): 101 warnings, AppendOnlyGuard 90 of them "
            + "(max 338 ms against 50); the budgets are not loose, so the owner decides raise or investigate before any tightening"),
    ];

    // Files named like measurement code that are permanent features, with the reason.
    internal static readonly IReadOnlyDictionary<string, string> Permanent = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [Persistence + "ModelMirror.cs"] = "The product model's copy of its eight fields onto cards (EffectiveCatalog); a catalog feature, not measurement",
    };

    private static readonly Regex MeasurementName = new("Shadow|Mirror", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Review dates -------------------------------------------------------------------------------------------------------

    // A date that has passed warns (annotation + test output) for GraceDays days and fails only after that, so the build never turns
    // red on the day itself and a branch that has not looked at the table yet still ships.
    internal const int GraceDays = 7;

    internal sealed record ReviewVerdict(IReadOnlyList<string> Warnings, IReadOnlyList<string> Failures);

    internal static ReviewVerdict Evaluate(IEnumerable<Family> families, TimeProvider clock)
    {
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var warnings = new List<string>();
        var failures = new List<string>();
        foreach (var family in families)
        {
            var late = today.DayNumber - family.ReviewBy.DayNumber;
            if (late <= 0) continue;
            var text = $"{family.Id}: review date {family.ReviewBy:yyyy-MM-dd} passed {late} day(s) ago (today {today:yyyy-MM-dd}). " +
                $"Ölçümü gözden geçir: ya sonraki faza geç (kılavuz §{family.GuideSection}: {family.Exit}) ya da ReviewBy tarihini DateReason içinde gerekçesiyle ileri al.";
            if (late > GraceDays) failures.Add(text + $" The {GraceDays}-day grace is over: the build fails.");
            else warnings.Add(text + $" Warning only for {GraceDays - late + 1} more day(s); then the build fails.");
        }
        return new ReviewVerdict(warnings, failures);
    }

    [Fact]
    public void No_family_is_more_than_a_week_past_its_review_date()
    {
        var verdict = Evaluate(Families, TimeProvider.System);
        foreach (var warning in verdict.Warnings)
        {
            output.WriteLine("WARNING " + warning);
            // GitHub Actions annotation (one line; the runner shows it on the run summary).
            Console.Out.WriteLine("::warning title=Shadow code review date passed::" + warning);
        }
        Assert.True(verdict.Failures.Count == 0, string.Join("\n", verdict.Failures));
    }

    [Fact]
    public void The_review_date_logic_is_silent_before_the_date_warns_for_a_week_and_fails_after()
    {
        var family = Families[0];
        foreach (var offset in new[] { -30, -1, 0 })
        {
            var quiet = Evaluate([family], new FixedClock(family.ReviewBy.AddDays(offset)));
            Assert.Empty(quiet.Warnings);
            Assert.Empty(quiet.Failures);
        }
        foreach (var offset in new[] { 1, 4, 7 })
        {
            var verdict = Evaluate([family], new FixedClock(family.ReviewBy.AddDays(offset)));
            var warning = Assert.Single(verdict.Warnings);
            Assert.Empty(verdict.Failures);
            Assert.Contains("Ölçümü gözden geçir", warning, StringComparison.Ordinal);
            Assert.Contains(family.Id, warning, StringComparison.Ordinal);
        }
        var failed = Evaluate([family], new FixedClock(family.ReviewBy.AddDays(8)));
        Assert.Empty(failed.Warnings);
        Assert.Contains(family.Id, Assert.Single(failed.Failures), StringComparison.Ordinal);
        // Each family is judged alone: one in grace, one past it, one not yet due.
        var three = new[]
        {
            family with { Id = "grace", ReviewBy = new DateOnly(2026, 5, 30) },
            family with { Id = "dead", ReviewBy = new DateOnly(2026, 5, 1) },
            family with { Id = "later", ReviewBy = new DateOnly(2027, 1, 1) },
        };
        var mixed = Evaluate(three, new FixedClock(new DateOnly(2026, 6, 1)));
        Assert.StartsWith("grace", Assert.Single(mixed.Warnings), StringComparison.Ordinal);
        Assert.StartsWith("dead", Assert.Single(mixed.Failures), StringComparison.Ordinal);
    }

    // The table itself --------------------------------------------------------------------------------------------------

    [Fact]
    public void Every_family_says_what_it_is_for_where_it_exits_and_why_its_date_is_what_it_is()
    {
        // The guide is an entry file and one file per chapter (docs/kilavuz/); a family's section is looked for in all of them.
        var guide = GuideDocument.AllText();
        Assert.Equal(Families.Count, Families.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count());
        foreach (var family in Families)
        {
            Assert.False(string.IsNullOrWhiteSpace(family.Purpose), $"{family.Id}: no purpose");
            Assert.False(string.IsNullOrWhiteSpace(family.Exit), $"{family.Id}: no exit condition");
            Assert.False(string.IsNullOrWhiteSpace(family.DateReason), $"{family.Id}: no reason for the review date");
            Assert.True(Regex.IsMatch(guide, $@"^#{{1,3}} {Regex.Escape(family.GuideSection)} ", RegexOptions.Multiline | RegexOptions.CultureInvariant),
                $"{family.Id}: the guide has no section {family.GuideSection}");
        }
    }

    [Fact]
    public void Every_file_pattern_of_a_family_finds_a_file_and_no_file_is_in_two_families()
    {
        var owner = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var family in Families)
            foreach (var pattern in family.Files)
            {
                var found = SourceFiles().Where(file => Matches(pattern, file)).ToList();
                Assert.True(found.Count > 0, $"{family.Id}: {pattern} matches no file (renamed or deleted: update the table)");
                foreach (var file in found)
                {
                    Assert.True(owner.TryAdd(file, family.Id), $"{file} is in {owner.GetValueOrDefault(file)} and in {family.Id}");
                }
            }
    }

    [Fact]
    public void No_src_file_named_Shadow_or_Mirror_is_missing_from_the_table()
    {
        var registered = Families.SelectMany(family => family.Files).ToList();
        var unlisted = SourceFiles()
            .Where(file => MeasurementName.IsMatch(Path.GetFileName(file)))
            .Where(file => !Permanent.ContainsKey(file) && !registered.Any(pattern => Matches(pattern, file)))
            .ToList();
        Assert.True(unlisted.Count == 0,
            "New measurement code starts with an entry in ShadowCodeRegistryArchitectureTests.Families (purpose, exit condition in the guide, review date), " +
            "or, if it is a permanent feature, in Permanent with the reason: " + string.Join(", ", unlisted));
        foreach (var file in Permanent.Keys) Assert.Contains(file, SourceFiles());
    }

    // The line growth itself is judged by .claude/scripts/shadow-code-growth-gate.sh against the merge base (tests/ops/
    // test-shadow-code-growth-gate.sh): it reads this file as text, so a family it could not read would never be compared. Each family is
    // `new("<id>",` alone on its line with its files on the next, and no other line looks like a family's first line.
    [Fact]
    public void The_growth_gate_can_read_every_family_of_this_table()
    {
        var root = TestRepository.Root();
        Assert.True(File.Exists(Path.Combine(root, ".claude/scripts/shadow-code-growth-gate.sh")), "the growth gate is missing");
        var text = File.ReadAllText(Path.Combine(root, "tests/MarketplaceHub.Application.Tests/ArchitectureTests/ShadowCodeRegistryArchitectureTests.cs"));
        Assert.Contains($"private const string Persistence = \"{Persistence}\";", text, StringComparison.Ordinal);
        var firstLines = Regex.Matches(text, @"^[ \t]+new\(""([a-z0-9-]+)"",[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant)
            .Select(match => match.Groups[1].Value).ToList();
        Assert.Equal(Families.Select(family => family.Id), firstLines);
        foreach (var family in Families)
        {
            var files = string.Join(", ", family.Files.Select(file => file.StartsWith(Persistence, StringComparison.Ordinal)
                ? $"Persistence + \"{file[Persistence.Length..]}\"" : $"\"{file}\""));
            Assert.True(Regex.IsMatch(text, $@"^[ \t]+new\(""{Regex.Escape(family.Id)}"",[ \t]*\r?\n[ \t]*\[{Regex.Escape(files)}\],[ \t]*\r?$",
                RegexOptions.Multiline | RegexOptions.CultureInvariant), $"{family.Id}: the next line after new(\"{family.Id}\", is not [{files}],");
        }
    }

    [Theory]
    [InlineData("src/A/Foo.cs", "src/A/Foo.cs", true)]
    [InlineData("src/A/Foo.cs", "src/A/Foo.Mirror.cs", false)]
    [InlineData("src/A/TenantFilter*.cs", "src/A/TenantFilterShadow.cs", true)]
    [InlineData("src/A/TenantFilter*.cs", "src/B/TenantFilterShadow.cs", false)]
    [InlineData("src/A/TenantFilter*.cs", "src/A/Other.cs", false)]
    public void A_pattern_is_a_path_with_star_standing_for_part_of_a_file_name(string pattern, string file, bool expected) => Assert.Equal(expected, Matches(pattern, file));

    internal static bool Matches(string pattern, string file) =>
        Regex.IsMatch(file, "^" + Regex.Escape(pattern).Replace(@"\*", "[^/]*", StringComparison.Ordinal) + "$", RegexOptions.CultureInvariant);

    private static IReadOnlyList<string> SourceFiles()
    {
        var root = TestRepository.Root();
        var separator = Path.DirectorySeparatorChar;
        return Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{separator}obj{separator}", StringComparison.Ordinal) && !file.Contains($"{separator}bin{separator}", StringComparison.Ordinal)
                && !file.Contains($"{separator}Migrations{separator}", StringComparison.Ordinal))
            .Select(file => Path.GetRelativePath(root, file).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private sealed class FixedClock(DateOnly day) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
    }
}
