using System.Collections.Concurrent;
using System.Reflection;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;
using Xunit.Sdk;

[assembly: MarketplaceHub.Application.Tests.TenantFilterShadowTrace]

namespace MarketplaceHub.Application.Tests;

// ARC-011, F1: the one tenant filter shadow of the test process. Every API host (ApiTestHost) and the tenant isolation tests' contexts
// observe with this instance, so EF keeps one internal service provider (and one query cache) for them instead of one for each fixture
// (EF warns, and the tests would fail, past twenty).
//
// What it has seen is cumulative, but the check is not: AssertNoUnknownPaths, run at the end of those classes, reports a path (entity and
// asking method) that no TenantFilterShadowKnownPaths entry names ONCE, in the first class that ends after the shadow saw it, and says which
// test was running when the shadow first saw it (TenantFilterShadowTraceAttribute). So a new legitimate path gives one clear failure, not
// one per class that ends later, and the result does not depend on the order the classes run in. (The classes that use the shared shadow
// are in the serial "postgres-integration" collection, which is what makes "the test running when it was first seen" exact.)
internal static class TenantFilterShadowTestSupport
{
    internal static readonly TenantFilterShadow Shared = new();
    internal static readonly TenantFilterShadowAudit Audit = new(Shared, UnknownEntries);

    internal static void AssertNoUnknownPaths() => Audit.AssertNoNewUnknownPaths();

    // The shapes the shadow saw from our own production code that the production list (TenantFilterShadowKnownPaths) does not name: what the
    // shadow itself calls unknown. Queries our tests write themselves (origin: the test assembly) are not judged.
    internal static List<TenantFilterShadow.Entry> UnknownEntries(TenantFilterShadow shadow) => [.. shadow.UnknownEntries.Where(x => x.Origin != "MarketplaceHub.Application.Tests")];

    internal static List<string> Unknown(TenantFilterShadow shadow) => [.. UnknownEntries(shadow).Select(x => $"{x.Entity}@{x.Caller} ({x.Shapes})")];
}

// The judging of one shadow: which paths are unknown (a function, so the unit test can use its own), which were reported already, and which
// test was running when each was first seen.
internal sealed class TenantFilterShadowAudit(TenantFilterShadow shadow, Func<TenantFilterShadow, IReadOnlyList<TenantFilterShadow.Entry>> unknown)
{
    private readonly object gate = new();
    private readonly HashSet<string> reported = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> firstSeenIn = new(StringComparer.Ordinal);

    internal static string Key(TenantFilterShadow.Entry entry) => $"{entry.Entity}@{entry.Caller}";

    // After a test: the paths the shadow has newly seen are credited to it.
    internal void NoteSeenDuring(string testName)
    {
        foreach (var entry in shadow.UnnamedEntries) firstSeenIn.TryAdd(Key(entry), testName);
    }

    // The unknown paths nobody has reported yet, each with the test that was running when it was first seen; they are reported now, once.
    internal List<string> TakeNewUnknown()
    {
        lock (gate)
        {
            return [.. unknown(shadow)
                .Where(x => reported.Add(Key(x)))
                .Select(x => $"{Key(x)} ({x.Shapes}), first seen while this test ran: {(firstSeenIn.TryGetValue(Key(x), out var test) ? test : "(not attributed)")}")];
        }
    }

    internal void AssertNoNewUnknownPaths()
    {
        var fresh = TakeNewUnknown();
        Assert.True(fresh.Count == 0,
            "A query of our own production code was compiled without a TenantId condition and no TenantFilterShadowKnownPaths entry names it (ARC-011). "
            + "Look at the query first: a lost tenant condition is a bug; a deliberate all-tenant or id-bound read is listed in TenantFilterShadowKnownPaths with its category and reason. "
            + "Reported once:\n    " + string.Join("\n    ", fresh));
    }
}

// After each test, credits the paths the shared shadow has newly seen to that test (the shared shadow's classes run one after the other).
[AttributeUsage(AttributeTargets.Assembly | AttributeTargets.Class | AttributeTargets.Method)]
internal sealed class TenantFilterShadowTraceAttribute : BeforeAfterTestAttribute
{
    public override void After(MethodInfo methodUnderTest) =>
        TenantFilterShadowTestSupport.Audit.NoteSeenDuring($"{methodUnderTest.DeclaringType?.FullName}.{methodUnderTest.Name}");
}
