using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// Tenant plan, acceptance row 9: a store's password and webhook secret are stored bound to their tenant and connection, so a value copied
// to another row does not open there (BoundSecretTests proves that of BoundSecret). Here: no code writes or reads one past it.
public sealed partial class StoreSecretScopeArchitectureTests
{
    // ArchitectureSource reads a dot inside a text as a space.
    [GeneratedRegex(@"CreateProtector\(\s*(?:BoundSecret\s*\.\s*CredentialPurpose|""MarketplaceHub WebhookVerifier v1"")\s*\)")]
    private static partial Regex StoreProtector();

    [GeneratedRegex(@"(?<!\bBoundSecret)\s*\.\s*(?:Unp|P)rotect\s*\(")]
    private static partial Regex Unbound();

    [Fact]
    public void A_stores_secret_is_only_written_and_read_bound_to_its_tenant_and_connection()
    {
        var files = ArchitectureSource.Files("src").Where(x => StoreProtector().IsMatch(x.Code)).ToList();
        Assert.True(files.Count >= 10, $"Only {files.Count} files make a protector of a store's secret; the scan no longer finds them.");
        Assert.Contains(files, x => x.File.EndsWith("TrendyolWebhookVerifier.cs", StringComparison.Ordinal));
        var past = files.SelectMany(x => Unbound().Matches(x.Code).Select(match => $"{x.File}:{ArchitectureSource.LineOf(x.Code, match.Index)}")).ToList();
        Assert.True(past.Count == 0, $"Use BoundSecret.ProtectForConnection and UnprotectForConnection: {string.Join(", ", past)}");
    }
}
