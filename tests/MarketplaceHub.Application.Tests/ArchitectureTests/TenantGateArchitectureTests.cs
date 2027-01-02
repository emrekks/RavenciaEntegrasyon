using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// A closed tenant sends nothing to a marketplace because the door every request passes asks first: the authentication handlers read the
// store's credential, and each of them calls TenantGate.EnsureOpenAsync before it. This holds only while nobody else reads a credential.
public sealed class TenantGateArchitectureTests
{
    // Readers of a connection's secret that send nothing with it, or only after a handler was asked. File -> how many reads.
    private static readonly IReadOnlyDictionary<string, int> OtherReaders = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        // Checks the signature of a webhook that came in.
        ["ShopifyWebhookVerifier.cs"] = 1,
        ["TrendyolWebhookVerifier.cs"] = 1,
        ["HepsiburadaWebhookVerifier.cs"] = 1,
        ["ShopifyAppSecret.cs"] = 1,
        // The webhook's own secret; the registration itself goes through the store's client.
        ["InstantNotificationService.cs"] = 2,
        // The key a store without a number of its own is known by in the installation's store directory; only its digest is kept.
        ["StoreClaims.cs"] = 1,
        // The secrets to hide in a run's log text.
        ["InlineRunSecrets.cs"] = 1,
        // "secrets check" (a command, no HTTP): whether the value opens, counted for the restore drill; nothing is sent or returned.
        ["StoredSecretsCheck.cs"] = 2,
    };

    private static readonly Regex Read = new(@"BoundSecret\.UnprotectForConnection\(", RegexOptions.CultureInvariant);

    [Fact]
    public void Every_authentication_handler_asks_the_tenant_gate_before_it_reads_the_credential()
    {
        var handlers = ArchitectureSource.Files("src").Where(source => source.File.EndsWith("AuthenticationHandler.cs", StringComparison.Ordinal) && Read.IsMatch(source.Code)).ToList();
        Assert.Equal(7, handlers.Count);
        Assert.All(handlers, handler =>
        {
            var load = Regex.Match(handler.Code, @"\bLoadAsync\(Guid tenantId, Guid connectionId,", RegexOptions.CultureInvariant);
            Assert.True(load.Success, $"{handler.File}: no LoadAsync(tenantId, connectionId, ...).");
            var ask = handler.Code.IndexOf("TenantGate.EnsureOpenAsync(", load.Index, StringComparison.Ordinal);
            var firstQuery = handler.Code.IndexOf("PlatformCredentials", load.Index, StringComparison.Ordinal);
            Assert.True(ask > 0 && ask < firstQuery, $"{handler.File}: LoadAsync must call TenantGate.EnsureOpenAsync before it reads the credential, or a closed tenant's requests go out.");
            Assert.True(handler.Code.IndexOf("TenantGate.AsTheWriteFoundIt(db, await db.PlatformConnections", load.Index, StringComparison.Ordinal) > ask,
                $"{handler.File}: LoadAsync must pass the store through TenantGate.AsTheWriteFoundIt, or a write under way at a closing is recorded as refused though the marketplace took it.");
        });
    }

    [Fact]
    public void Nobody_else_reads_a_connections_secret()
    {
        var found = ArchitectureSource.Files("src")
            .Where(source => !source.File.EndsWith("AuthenticationHandler.cs", StringComparison.Ordinal))
            .Select(source => (File: Path.GetFileName(source.File), Count: Read.Count(source.Code)))
            .Where(source => source.Count > 0)
            .ToDictionary(source => source.File, source => source.Count);
        var grown = found.Where(source => source.Value > OtherReaders.GetValueOrDefault(source.Key)).Select(source => $"{source.Key}: {source.Value}").ToList();
        Assert.True(grown.Count == 0, "A store's credential is read outside the authentication handlers, past the lock that stops a closed tenant's requests (TenantGate). Load it through the handler:\n    " + string.Join("\n    ", grown));
    }
}
