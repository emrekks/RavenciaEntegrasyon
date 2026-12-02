using System.Text.RegularExpressions;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Review of WA-2 (2 Dec 2026): which blocks are the owner's settings (neither the bell nor the counters) is an explicit
// list, not a "_DISABLED" suffix: a new "..._DISABLED" code counts as a problem until it is decided here on purpose.
public sealed class OpenJobFailuresSettingCodesTests
{
    // "..._DISABLED" codes in the code that are a problem, or no job's code at all; each one decided.
    private static readonly string[] Decided =
    [
        "LISTING_PROFILE_DISABLED",              // a publish refused: the owner has to switch the listing profile on
        "STOCK_WRITE_HELD_PRICE_POLICY_DISABLED", // an operational issue's code, not a job's
        "AUTH_MFA_DISABLED", "USER_DISABLED",     // sign-in answers
        "INSTANT_NOTIFICATIONS_DISABLED"          // a webhook subscription state
    ];

    private static readonly Regex DisabledCode = new("\"([A-Z0-9_]+_DISABLED)\"", RegexOptions.CultureInvariant);

    [Fact]
    public void Every_disabled_code_in_the_code_is_decided_and_every_setting_code_exists()
    {
        var source = Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(File.ReadAllText)
            .ToList();
        var codes = source.SelectMany(text => DisabledCode.Matches(text).Select(match => match.Groups[1].Value)).ToHashSet(StringComparer.Ordinal);
        Assert.Empty(codes.Where(code => !OpenJobFailures.SettingBlockCodes.Contains(code) && !Decided.Contains(code)).Order());
        Assert.All(OpenJobFailures.SettingBlockCodes, code => Assert.Contains(source, text => text.Contains($"\"{code}\"", StringComparison.Ordinal)));
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "MarketplaceHub.sln"))) return directory.FullName;
        throw new InvalidOperationException("MarketplaceHub.sln not found above the test output.");
    }
}
