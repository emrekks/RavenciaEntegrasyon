using System.Reflection;
using System.Text.RegularExpressions;
using MarketplaceHub.Application;
using Xunit;
using Xunit.Abstractions;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// Owner decision, 10 Dec 2026: with external writes off no call goes to a marketplace or an invoice provider, a test
// environment included, without exception. A STAGE connection used to skip the write switches (the server's
// FeatureFlags:ExternalWrites and the connection's own switch) in a dozen places, each written as "STAGE, or the switches on"
// (Hepsiburada's first, Trendyol's and E-Faturam's after it). Now no function says a STAGE connection skips them: a STAGE
// connection meets the same gates as a PRODUCTION one, and the concept (IntegrationRuntimePolicy.StageSkipsWriteSwitches and
// its stored-connection twins) is gone.
//
// This guard reads the source as text, so it can only catch the shapes the old bypasses had: a STAGE test (a variable named
// stage..., or the "STAGE" environment string) joined by || to a write-switch check, a switch check that is skipped with &&
// for a STAGE connection, a removed name that carried the exception, and E-Faturam's old "STAGE, or PRODUCTION with switches"
// gate. It cannot see a bypass written another way; WritePermissionPostgreSqlTests covers that side: its matrix runs the real
// services, jobs and adapters of every marketplace with the STAGE environment and each switch off, and the real path must
// agree with WritePermission.Evaluate (closed for every marketplace), and its explicit test-environment tests count the
// marketplace calls (none) on the manual paths of Hepsiburada and Trendyol.
public sealed partial class StageWriteSwitchBypassArchitectureTests(ITestOutputHelper output)
{
    // ... stage || <something with a switch check>: "stage || Writes", "stage || WritesEnabled(...)", "STAGE ... || WritesEnabled(".
    [GeneratedRegex(@"(?:\b(?:is)?stage\w*|""STAGE"")(?:(?!&&)[^;{}]){0,100}\|\|\s*(?:await\s+)?[\w.]*(?:WritesEnabled|\bWrites\b)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex StageOrSwitches();

    // ... !stage && !<switch check>: the switch check is skipped for a STAGE connection.
    [GeneratedRegex(@"!\s*(?:(?:is)?stage\w*|string\.Equals\([^;{}]*""STAGE""[^;{}]*\))\s*&&\s*!\s*(?:await\s+)?[\w.]*(?:WritesEnabled|\bWrites\b|\bGlobal\b|\bSwitch\b)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex StageSkipsSwitchCheck();

    // The names and shapes that said "the switches do not apply to a STAGE connection": the exception's own function and its
    // stored-connection twin, the manual-write helper built on it, the Hepsiburada upload rule, and E-Faturam's old gate
    // (a manual STAGE connection, or a PRODUCTION one with the switches).
    [GeneratedRegex(@"StageSkipsWriteSwitches|StageSkipsSwitches|ManualWriteSwitchesOpen|IsManualStagePriceInventory|\(\s*!\s*hepsiburadaStageManual\s*&&|IsManualStage\([^;{}()]*\)\s*\|\|\s*\(\s*(?:IntegrationRuntimePolicy\.)?IsProduction", RegexOptions.CultureInvariant)]
    private static partial Regex RemovedStageSkip();

    internal static Dictionary<string, int> Bypasses(IEnumerable<(string File, string Code)> files) =>
        files.Select(x => (x.File, Count: StageOrSwitches().Matches(x.Code).Count + StageSkipsSwitchCheck().Matches(x.Code).Count + RemovedStageSkip().Matches(x.Code).Count))
            .Where(x => x.Count > 0).ToDictionary(x => x.File, x => x.Count, StringComparer.Ordinal);

    // No file may hold one: the baseline is empty and stays empty.
    private static readonly Dictionary<string, int> Allowed = new(StringComparer.Ordinal);

    [Fact]
    public void No_gate_lets_a_stage_connection_skip_the_write_switches() =>
        ArchitectureSource.AssertNotGrown(ArchitectureSource.Compare(Bypasses(ArchitectureSource.Files("src")), Allowed), nameof(StageWriteSwitchBypassArchitectureTests),
            "a STAGE connection meets the write switches like a PRODUCTION one in every service, job and adapter; do not test the environment to skip them (IntegrationRuntimePolicy.AllowsManualWrite needs both for STAGE too).",
            output);

    // The policy names no function that skips the switches: the concept is gone, not only its callers.
    [Fact]
    public void The_runtime_policy_has_no_member_that_skips_the_write_switches()
    {
        var names = typeof(IntegrationRuntimePolicy).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Select(method => method.Name).Where(name => name.Contains("Skip", StringComparison.Ordinal)).ToList();
        Assert.True(names.Count == 0, $"IntegrationRuntimePolicy must not name a STAGE exception to the write switches: {string.Join(", ", names)}");
    }

    // Every Hepsiburada adapter write asks ExternalWriteGate.AllowsRuntimeWrite and nothing else: "an operational STAGE connection
    // writes manually" is how a SIT write used to pass, so the adapter names none of the functions that say so.
    [Fact]
    public void The_hepsiburada_adapter_reads_no_environment_gate_of_its_own()
    {
        var offenders = ArchitectureSource.Files("src/MarketplaceHub.Infrastructure/Adapters/Hepsiburada")
            .Where(file => EnvironmentGate().IsMatch(file.Code)).Select(file => file.File).ToList();
        Assert.True(offenders.Count == 0, $"{nameof(StageWriteSwitchBypassArchitectureTests)}: a Hepsiburada adapter write is gated by ExternalWriteGate.AllowsRuntimeWrite only:\n    {string.Join("\n    ", offenders)}");
    }

    [GeneratedRegex(@"\b(?:IsManualStage|IsOperationalStage|AllowsManualWrite|StageSkipsWriteSwitches)\b", RegexOptions.CultureInvariant)]
    private static partial Regex EnvironmentGate();

    // The shapes of the removed bypasses (each taken from the code before 10 Dec 2026) and of gates that are fine.
    [Theory]
    [InlineData("return connection is not null && (string.Equals(connection.Environment, \"STAGE\", StringComparison.OrdinalIgnoreCase) || WritesEnabled(connection.SettingsJson));", 1)]
    [InlineData("if (!string.Equals(connection.Environment, \"STAGE\", StringComparison.OrdinalIgnoreCase) && !WritesEnabled(connection.SettingsJson)) return false;", 1)]
    [InlineData("if (!stage && !await WritesEnabled(tenantId, package.ConnectionId, cancellationToken)) return Fail();", 1)]
    [InlineData("chain.Stage(Runs && (stage || Writes) && Lenient(policy), Reasons.Fallback(\"X\"));", 1)]
    [InlineData("(!stage && !Global, Reasons.GlobalOff), (!stage && !Switch, Reasons.SwitchOff)", 2)]
    [InlineData("var externalWritesEnabled = stageConnection || await WritesEnabled(tenantId, claim.ConnectionId, cancellationToken);", 1)]
    [InlineData("var hepsiburadaStageManual = HepsiburadaStageCertificationPolicy.IsManualStagePriceInventory(connection, payload.Manual);", 1)]
    [InlineData("if (!hepsiburadaStageManual && !WritesEnabled(connection.SettingsJson)) return Blocked();", 1)]
    // Removed in the second step (Trendyol's and E-Faturam's test environments): the exception's function, its stored-connection
    // twin, the helper built on it, the variable that held it, and E-Faturam's gate.
    [InlineData("if (!IntegrationRuntimePolicy.StageSkipsWriteSwitches(connection) && !WritesEnabled(connection.SettingsJson)) return false;", 1)]
    [InlineData("if (!await StageSkipsWriteSwitches(tenantId, id, ct) && !await WritesEnabled(tenantId, id, ct)) return Fail();", 1)]
    [InlineData("private bool ManualWriteSwitchesOpen(PlatformConnection connection) => WritesEnabled(connection.SettingsJson);", 1)]
    [InlineData("var skips = StageSkipsSwitches; chain.Stage(Runs && (skips || Writes), Reasons.Fallback(\"X\"));", 1)]
    [InlineData("IntegrationRuntimePolicy.IsManualStage(configured.Connection, context) || (IntegrationRuntimePolicy.IsProduction(configured.Connection) && GlobalWritesEnabled && configured.ExternalWritesEnabled);", 1)]
    [InlineData("IsManualStage(configured.Connection, context) || (IsProduction(configured.Connection) && GlobalWritesEnabled);", 1)]
    // Fine: a switch check that always runs, E-Faturam's gate as it is now (both switches for either environment), a STAGE test with no switch in it.
    [InlineData("if (!WritesEnabled(connection.SettingsJson)) return Blocked();", 0)]
    [InlineData("(IntegrationRuntimePolicy.IsManualStage(configured.Connection, context) || IntegrationRuntimePolicy.IsProduction(configured.Connection)) && GlobalWritesEnabled && configured.ExternalWritesEnabled;", 0)]
    [InlineData("job.AvailableAt = now.AddSeconds(stage ? 0 : writePolicy.IntervalSeconds);", 0)]
    [InlineData("var actions = stage ? HepsiburadaActions : await CapabilityValues(tenantId, id, code, \"allowedActions\", ct);", 0)]
    public void The_scanner_finds_the_old_bypass_shapes_and_only_those(string source, int expected)
    {
        var files = new[] { ("src/x.cs", ArchitectureSource.Code(source)) };
        Assert.Equal(expected, Bypasses(files).GetValueOrDefault("src/x.cs"));
    }

    [Fact]
    public void A_new_bypass_is_refused()
    {
        var files = new[] { ("src/MarketplaceHub.Infrastructure/Persistence/ShipmentService.cs", ArchitectureSource.Code("if (!stage && !await WritesEnabled(t, c, ct)) return Fail();")) };
        Assert.Single(ArchitectureSource.Compare(Bypasses(files), Allowed).Grown);
    }
}
