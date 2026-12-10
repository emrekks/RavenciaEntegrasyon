using System.Text.RegularExpressions;
using Xunit;
using Xunit.Abstractions;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// Owner decision, 10 Dec 2026: with external writes off no call goes to a marketplace, its test environment included.
// A Hepsiburada STAGE (SIT) connection used to skip the write switches (the server's FeatureFlags:ExternalWrites and the
// connection's own switch) in a dozen places, each written as "STAGE, or the switches on". Now one function says which
// STAGE connections still skip them (IntegrationRuntimePolicy.StageSkipsWriteSwitches: Trendyol's only), and a gate asks it.
//
// This guard reads the source as text, so it can only catch the shapes the old bypasses had: a STAGE test (a variable named
// stage..., or the "STAGE" environment string) joined by || to a write-switch check, or a switch check that is skipped with
// && for a STAGE connection. It cannot see a bypass written another way; WritePermissionPostgreSqlTests covers that side: its
// matrix runs the real services, jobs and adapters of every marketplace with the STAGE environment and each switch off, and the
// real path must agree with WritePermission.Evaluate (closed for Hepsiburada, open for Trendyol), and the explicit Hepsiburada tests in
// WritePermissionPostgreSqlTests count the marketplace calls (none) on the Hepsiburada manual paths.
public sealed partial class StageWriteSwitchBypassArchitectureTests(ITestOutputHelper output)
{
    // ... stage || <something with a switch check>: "stage || Writes", "stage || WritesEnabled(...)", "STAGE ... || WritesEnabled(".
    [GeneratedRegex(@"(?:\b(?:is)?stage(?!skips)\w*|""STAGE"")(?:(?!&&)[^;{}]){0,100}\|\|\s*(?:await\s+)?[\w.]*(?:WritesEnabled|\bWrites\b)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex StageOrSwitches();

    // ... !stage && !<switch check>: the switch check is skipped for a STAGE connection.
    [GeneratedRegex(@"!\s*(?:(?:is)?stage(?!skips)\w*|string\.Equals\([^;{}]*""STAGE""[^;{}]*\))\s*&&\s*!\s*(?:await\s+)?[\w.]*(?:WritesEnabled|\bWrites\b|\bGlobal\b|\bSwitch\b)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex StageSkipsSwitchCheck();

    // The Hepsiburada upload rule that said "the switches do not apply to it".
    [GeneratedRegex(@"IsManualStagePriceInventory|\(\s*!\s*hepsiburadaStageManual\s*&&", RegexOptions.CultureInvariant)]
    private static partial Regex RemovedHepsiburadaSkip();

    internal static Dictionary<string, int> Bypasses(IEnumerable<(string File, string Code)> files) =>
        files.Select(x => (x.File, Count: StageOrSwitches().Matches(x.Code).Count + StageSkipsSwitchCheck().Matches(x.Code).Count + RemovedHepsiburadaSkip().Matches(x.Code).Count))
            .Where(x => x.Count > 0).ToDictionary(x => x.File, x => x.Count, StringComparer.Ordinal);

    // No file may hold one: the baseline is empty and stays empty.
    private static readonly Dictionary<string, int> Allowed = new(StringComparer.Ordinal);

    [Fact]
    public void No_gate_lets_a_stage_connection_skip_the_write_switches() =>
        ArchitectureSource.AssertNotGrown(ArchitectureSource.Compare(Bypasses(ArchitectureSource.Files("src")), Allowed), nameof(StageWriteSwitchBypassArchitectureTests),
            "a STAGE connection meets the write switches like a PRODUCTION one; ask IntegrationRuntimePolicy.StageSkipsWriteSwitches (SalesContext.StageSkipsWriteSwitches for a stored connection) instead of testing the environment.",
            output);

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
    // Fine: the one function that names the exception, a switch check that always runs, and a STAGE test with no switch in it.
    [InlineData("if (!IntegrationRuntimePolicy.StageSkipsWriteSwitches(connection) && !WritesEnabled(connection.SettingsJson)) return false;", 0)]
    [InlineData("if (!await StageSkipsWriteSwitches(tenantId, id, ct) && !await WritesEnabled(tenantId, id, ct)) return Fail();", 0)]
    [InlineData("if (!WritesEnabled(connection.SettingsJson)) return Blocked();", 0)]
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
