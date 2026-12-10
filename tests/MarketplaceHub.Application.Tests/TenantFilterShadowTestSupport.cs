using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-011, F1: the one tenant filter shadow of the test process. Every API host (ApiTestHost) and the tenant isolation tests' contexts
// observe with this instance, so EF keeps one internal service provider (and one query cache) for them instead of one for each fixture
// (EF warns, and the tests would fail, past twenty). What it has seen is cumulative: AssertNoUnknownPaths, run at the end of those
// classes, fails when any query of our own production code lost its TenantId condition and no TenantFilterShadowKnownPaths entry names it.
internal static class TenantFilterShadowTestSupport
{
    internal static readonly TenantFilterShadow Shared = new();

    internal static void AssertNoUnknownPaths()
    {
        var unknown = TenantFilterShadowKnownPaths.Unknown(Shared);
        Assert.True(unknown.Count == 0, "Queries without a TenantId condition that no TenantFilterShadowKnownPaths entry names (ARC-011):\n    " + string.Join("\n    ", unknown));
    }
}
