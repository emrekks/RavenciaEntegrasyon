using System.Text.RegularExpressions;
using Xunit;
using Xunit.Abstractions;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// The measurement ("shadow") code of 9-11 Dec 2026 (the offer write shadow and mirror, the write-gate shadow, the tenant filter
// shadow, the save-hook time budgets) is code that measures and decides nothing; each family has an exit condition in
// docs/ISLEYIS-KILAVUZU.md, and those conditions were not enforced by anything (the audit of 11 Dec 2026 counted ~2,700 lines
// growing). This is the one table of those families: what each is for, where its exit condition stands in the guide, the date by
// which a person must look at it again, and a line ceiling that only falls. Three rules follow from it:
//   - a family more than seven days past its review date fails the build (it warns until then): either move to the next phase (and delete or evolve the code) or push the
//     date forward in ONE line of this table with the reason in DateReason; the date is a dated decision, never a silent default;
//   - the family's source lines may not grow (a number that fell is printed: lower MaxLines, never a failure, so a branch that
//     removes code never breaks another branch's merge);
//   - a src file whose name says Shadow or Mirror and that is in no family fails until it is added here (or named a permanent
//     feature in Permanent): new measurement code cannot start unlisted.
// The review dates are the dates the guide's own counters end (the owner's 3-day exit measurement of 11 Dec 2026: the offer
// mirror's and the write gates' on 13 Dec 2026, the tenant shadow's on 14 Dec) plus three days, so the build does not turn red the moment a counter ends.
public sealed class ShadowCodeRegistryArchitectureTests(ITestOutputHelper output)
{
    internal sealed record Family(string Id, string[] Files, string Purpose, string GuideSection, string Exit, DateOnly ReviewBy, string DateReason, int MaxLines);

    private const string Persistence = "src/MarketplaceHub.Infrastructure/Persistence/";

    // Lines are counted as File.ReadAllLines does (the numbers of 11 Dec 2026, merged main 70834da1d).
    internal static readonly IReadOnlyList<Family> Families =
    [
        new("offer-write-shadow",
            [Persistence + "OfferWriteShadow.cs", Persistence + "OfferWriteDiffMemory.cs", Persistence + "OfferWriteShadow.ReadVerify.cs", Persistence + "OfferWriteShadow.Decision.cs"],
            "F0: folds the price/stock line's own record into the offer write model and compares the send decision with the model's answer (integration.offer_write_shadow_diffs); decides nothing, except "
            + "OfferWriteShadow.Decision.cs: the F2 per-platform DecideFrom switch and the model read the send decision uses when it is on (F3 re-homes them before the family is deleted)",
            "2.11",
            "Mirror on and no unexplained diff for 3 days, then F2 (readers move to the model, owner approval), then the shadow, the auditor and the table are deleted",
            new DateOnly(2027, 1, 10), "F4 (owner, 20 Dec 2026: the model is the one decision source, accepted reasons on by default) ships with this family still needed: "
            + "OfferWriteShadow.cs is the model's writer (the fold) and Decision.cs its switches and decision read, so they are re-homed, not deleted; the decision "
            + "comparison rows (LEGACY_SENT_SHADOW_IDLE, LEGACY_SETTLED_SHADOW_DUE, IDLE_ON_LEGACY) measure F4's first week against the old rule and go with the "
            + "re-homing once that week (and three nights) is read on live",
            // Raised 1240 -> 1419 on 11 Dec 2026 (plan of AMBIGUOUS lanes, options E and A): the duplicate-send check with its
            // currency guard and the deep nightly read that clears an AMBIGUOUS lane (OfferWriteShadow.ReadVerify.cs); both clear
            // the 37 lanes F2 would otherwise send once more, and leave with the family.
            // Raised 1419 -> 1518 on 14 Dec 2026 (F2, first slice): OfferWriteShadow.Decision.cs, the per-platform DecideFrom switch,
            // the decision's model read on its own connection, its counters and MODEL_DECISION rows; leaves with the family in F3.
            // Raised 1518 -> 1708 on 14 Dec 2026 (F2, slices 2 and 3): the Accept switch with its start-up warning and counter
            // (OfferWriteShadow.Decision.cs) and the measured counterparts of the repeat rules and the reconcile diff (OfferWriteShadow.Repeats.cs).
            // Raised 1708 -> 1713 on 14 Dec 2026 (review M2, L3): the price-lane-only start-up line of the Accept switch and a reconcile
            // fingerprint stable per offer and difference.
            // Raised 1713 -> 1749 on 14 Dec 2026 (re-review): the accepted reasons' guards read on the shadow's own connection and
            // timeout, failing open toward sending, and the read value in the reconcile fingerprint.
            // Lowered 1749 -> 1594 on 19 Dec 2026 (F3): OfferWriteShadow.Repeats.cs, the measured-only counterparts of the repeat
            // rules and the reconcile diff (MODEL_REPEAT_RULE, MODEL_RECONCILE), deleted with its four calls.
            // Raised 1594 -> 1598 on 19 Dec 2026 (review of F3): the model read of the send log's previous values runs on the shadow's
            // own connection and timeout (ReadDecisionRowsAsync, decision: false) with its own counter and warning.
            // Raised 1598 -> 1601 on 20 Dec 2026 (F4): the accepted reasons' default (AcceptByDefault, NONE) on the Accept switch.
            1601),
        new("offer-write-mirror",
            [Persistence + "OfferWriteShadow.Mirror.cs", Persistence + "OfferWriteMirrorSave.cs", Persistence + "OfferWriteMirrorAudit.cs", Persistence + "JobProcessing/PriceStockService.OfferWriteMirror.cs"],
            "F1: writes the model's confirmed value in the same transaction as LastSent*, and the hourly scan that counts lanes where the two differ; decides nothing",
            "2.11",
            "Both scan numbers 0 for 3 days in a row (or every remaining offer explained, the 39 AMBIGUOUS lanes included) and no MIRROR_DIVERGED row, then F2 and deletion",
            new DateOnly(2027, 1, 10), "F4 (20 Dec 2026): the readers of \"sent\" read the model rows (OfferConfirmed) the mirror writes in the pipeline's own transaction, "
            + "so the mirror is no longer measurement but the model's write path, and the hourly scan is the check that LastSent* (still the fold's source) and the "
            + "model agree (0 parted on live since 10 Dec 2026); both are re-homed with the shadow family once F4's first week is read",
            // Raised 322 -> 353 on 11 Dec 2026: the hourly scan's third number (lanes stuck AMBIGUOUS or UNKNOWN, aged by the send
            // log) and its line kept byte for byte with the count at its end (OfferWriteMirrorAuditor.Report), same plan.
            // Raised 353 -> 360 on 14 Dec 2026 (F2, slice 3): the scan's "Kod Yok" count (ACTIVE offers without a code) at the end of its line.
            360),
        new("write-gate-shadow",
            [Persistence + "WriteGateShadow.cs", Persistence + "WriteGateShadowHooks.cs", Persistence + "WriteGateShadowCommits.cs"],
            "Compares the own gate decision of each send path not bound yet (publication, invoice link, order action, the full-reconcile slots) with WritePermission's answer from the connection's recorded state; decides nothing",
            "2.2",
            "3 days (a night and an hourly round included) with no write-gate mismatch, then the paths call WritePermission.Evaluate (owner approval; changes the write behaviour), then the shadow and its calls are deleted",
            new DateOnly(2026, 12, 27), "Owner approved F2 on 13 Dec 2026 (33,485 comparisons, 0 difference on worker paths); F2 in progress. Checked 17 Dec 2026 (journal 13-17 Dec): "
            + "shadow 0 different in 44,850 worker and 234 API comparisons, bound gates 0 different in 214,481 worker and 503 API decisions; 5 automatic paths bound, "
            + "6 (PriceChangeEnqueue, panel send and submit, publication, invoice link, order action) still on their own gate; date kept, the owner's F2 target. "
            + "19 Dec 2026 (ARC-012 F3, journal 15-18 Dec: 0 mismatch lines, price edit 68 API comparisons 0 different, no panel send happened): PriceChangeEnqueue, panel "
            + "send and submit bound by WriteGateBindingTests' whole-input proof; publication, invoice link and order action unmeasured, date kept",
            // Raised 300 -> 412 on 14 Dec 2026: the comparisons of decisions taken inside a transaction run after the commit
            // (WriteGateShadowCommits, the API's blind spot: 427 decisions skipped on live 10-13 Dec), same plan. Raised 412 -> 448
            // the same day: the bound gates' comparison with their own checks (RecordBound, F2 with the roles swapped); 448 -> 452
            // for the invoice hook's switched-off binding (step C). Raised 452 -> 516 on 14 Dec 2026 (review of F2): the commit hook
            // keys each comparison by its transaction id and drops what a disposed transaction left behind, a bound difference is an
            // Error line, and the start-up line names every switch's effective value and each typo. 516 -> 515 on 19 Dec 2026 (F3).
            515),
        new("tenant-filter-shadow",
            [Persistence + "TenantFilter*.cs"],
            "Reads the compiled query tree and counts the tenant-owned roots that carry no TenantId condition, classed by the known-paths list; changes and rejects nothing",
            "2.12",
            "Unknown (entity, caller) pairs 0 for 3 days in the api and the worker, then F2 (HasQueryFilter per entity, owner approval); the shadow evolves into F2 and is not simply deleted",
            // 528 (was 523), 17 Dec 2026: the background run sweep's five all-tenant reads (BackgroundRunSweep), listed so they are not counted as unknown.
            // 523 (was 515), 13 Dec 2026: five reviewed known paths (live unknown pairs whose query cannot take a tenant condition) and the async-lambda caller name fix.
            // 20 -> 24 Dec 2026, measured 17 Dec 2026 (journal of both processes 13 Dec 14:27Z - 17 Dec 18:20Z, "Tenant filter shadow" lines): the
            // 13 Dec pairs were reviewed (known paths or tenant conditions on main), but two newer pairs are still unknown: the worker's
            // IntegrationJob@StockDispatchOrigin.ReadAsync (7 warnings 16 Dec 18:57Z - 17 Dec 17:51Z, a job read by id without TenantId) and the
            // API's Brand@InventoryService.PreviewStockResendAsync (3 warnings 15-16 Dec, the brand join of the stock resend preview). The 3-day
            // clean window starts once both are fixed on live (earliest 18 Dec: 18-21 Dec), plus the three days the first dates gave. The same
            // change gives both reads their own tenant condition (StockDispatchOrigin.Job, StockResendCard.Query; no known-path entry).
            new DateOnly(2026, 12, 24), "Exit not met on 17 Dec 2026: 2 unknown pairs open (IntegrationJob@StockDispatchOrigin.ReadAsync in the worker, last 17 Dec 17:51Z; "
            + "Brand@InventoryService.PreviewStockResendAsync in the API, last 16 Dec 19:39Z), both given their tenant condition in the same change; "
            + "then 3 clean days (18-21 Dec) and 3 to read them. F2 itself waits for the owner", 528),
        new("shared-reference-store",
            [Persistence + "SharedReferenceVerifier.cs"],
            "ARC-010: compares the shared reference store with every connection's own current lists, entry by entry (a daily worker pass, on by code default "
            + "since 19 Dec 2026, References:SharedStore:Verify); reads only and decides nothing. The store's writer (SharedReferenceStore.cs) and its brand "
            + "reader (SharedReferenceReads.cs, off by default) are the store itself and stay",
            "2.13",
            "Verify on in production and 0 lists different for at least one full read round (the weekly Trendyol brand read included) and every list read since "
            + "the deploy equal; then References:SharedStore:Reads on (brands), the readers of the other kinds move, phase 4 stops the per-connection writes and "
            + "the verifier is deleted",
            // Kept 28 Dec 2026, 19 Dec 2026: Writes and Verify turned on by code default (live 0 shared rows until then, no copy or verifier line in 5 days);
            // the first verifier line comes 20 min after the deploy, the weekly Trendyol brand read (last 18 Dec 17:26Z) about 25 Dec.
            new DateOnly(2026, 12, 28), "Writes and Verify on by code default from 19 Dec 2026; by 28 Dec the verifier lines of a week and one weekly brand read "
            + "show whether Reads can go on (0 different) or what differs", 147),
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
            // 126 -> 129, 17 Dec 2026: why AppendOnlyGuard was slow was found (nine full change detections per save, and the first save of a
            // process paying its cold start); the detection became its own step, ChangeDetection, with its own budget row (3 lines).
            // 129 -> 136, same day: the first save of a process is counted but not warned of (SaveHookBudget.TakeFirstSave, 7 lines).
            new DateOnly(2026, 12, 28), "Week 10-17 Dec 2026 read from the over-budget warnings (no histogram exporter on live): 101 warnings, AppendOnlyGuard 90 of them "
            + "(max 338 ms against 50); the budgets are not loose, so the owner decides raise or investigate before any tightening", 136),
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
            Assert.True(family.MaxLines > 0, $"{family.Id}: no line ceiling");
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
            "New measurement code starts with an entry in ShadowCodeRegistryArchitectureTests.Families (purpose, exit condition in the guide, review date, line ceiling), " +
            "or, if it is a permanent feature, in Permanent with the reason: " + string.Join(", ", unlisted));
        foreach (var file in Permanent.Keys) Assert.Contains(file, SourceFiles());
    }

    [Fact]
    public void The_line_ceilings_only_fall()
    {
        var root = TestRepository.Root();
        var failures = new List<string>();
        foreach (var family in Families)
        {
            var lines = SourceFiles().Where(file => family.Files.Any(pattern => Matches(pattern, file)))
                .Sum(file => File.ReadAllLines(Path.Combine(root, file)).Length);
            if (lines > family.MaxLines) failures.Add($"{family.Id}: {lines} lines > ceiling {family.MaxLines}");
            else if (lines < family.MaxLines) output.WriteLine($"{family.Id} fell to {lines} lines: lower MaxLines from {family.MaxLines} (never a failure).");
        }
        Assert.True(failures.Count == 0, "Measurement code may not grow; the ceiling goes down with the code, and a deliberate rise is a reviewed, reasoned change of this table:\n" + string.Join("\n", failures));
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
