using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// O7 / ARC-004 (audit 6 Dec 2026): no rewrite of the API layer (a separate services project was rejected as YAGNI), only
// the rule for new code: an endpoint calls a service and does not take AppDbContext itself. The files that use it today
// are listed with how often. No new file and no further use is accepted; a count that drops is only printed (lower the
// baseline), so a branch that removes a use never breaks another branch's merge.
public sealed partial class ApiDbContextArchitectureTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [GeneratedRegex(@"\bAppDbContext\b", RegexOptions.CultureInvariant)]
    private static partial Regex DbContextName();

    // Uses of AppDbContext in code (comments and strings excluded) per API file, 7 Dec 2026.
    private static readonly Dictionary<string, int> Allowed = new(StringComparer.Ordinal)
    {
        ["src/MarketplaceHub.Api/Catalog/ApiIdempotencyRetentionService.cs"] = 1,
        ["src/MarketplaceHub.Api/Catalog/CatalogEndpoints.ProductMediaItems.cs"] = 5,
        ["src/MarketplaceHub.Api/Catalog/CatalogEndpoints.ProductMediaOrder.cs"] = 4,
        ["src/MarketplaceHub.Api/Catalog/CatalogEndpoints.ProductMediaRules.cs"] = 1,
        ["src/MarketplaceHub.Api/Catalog/CatalogEndpoints.ProductMediaWrites.cs"] = 2,
        ["src/MarketplaceHub.Api/Catalog/CatalogEndpoints.cs"] = 4,
        ["src/MarketplaceHub.Api/Catalog/IdempotencyMiddleware.cs"] = 4,
        ["src/MarketplaceHub.Api/Dashboard/DashboardEndpoints.cs"] = 1,
        ["src/MarketplaceHub.Api/Invoicing/InvoicingEndpoints.DocumentAndStatusWrites.cs"] = 5,
        ["src/MarketplaceHub.Api/Invoicing/InvoicingEndpoints.ManualDocumentDelivery.cs"] = 3,
        ["src/MarketplaceHub.Api/Invoicing/InvoicingEndpoints.ManualDocuments.cs"] = 1,
        ["src/MarketplaceHub.Api/Invoicing/InvoicingEndpoints.cs"] = 9,
        ["src/MarketplaceHub.Api/Marketplace/MarketplaceEndpoints.InstantProcess.cs"] = 1,
        ["src/MarketplaceHub.Api/Marketplace/MarketplaceEndpoints.Resets.cs"] = 3,
        ["src/MarketplaceHub.Api/Marketplace/MarketplaceEndpoints.ReturnEvidence.cs"] = 1,
        ["src/MarketplaceHub.Api/Marketplace/MarketplaceEndpoints.cs"] = 7,
        ["src/MarketplaceHub.Api/Marketplace/QuestionEndpoints.cs"] = 1,
        ["src/MarketplaceHub.Api/Marketplace/WebhookRouteGate.cs"] = 1,
        ["src/MarketplaceHub.Api/Operations/BreakGlassService.cs"] = 1,
        ["src/MarketplaceHub.Api/Operations/JobEndpoints.cs"] = 2,
        ["src/MarketplaceHub.Api/Operations/JobQueueHealthCheck.cs"] = 1,
        ["src/MarketplaceHub.Api/Operations/OrderQuarantineEndpoints.cs"] = 4,
        ["src/MarketplaceHub.Api/Operations/OrderReadHealthCheck.cs"] = 1,
        ["src/MarketplaceHub.Api/Operations/PostgresHealthCheck.cs"] = 1,
        ["src/MarketplaceHub.Api/Operations/PurgedFileRetentionService.cs"] = 6,
        ["src/MarketplaceHub.Api/Operations/ReturnQuarantineEndpoints.cs"] = 3,
        ["src/MarketplaceHub.Api/Program.cs"] = 1,
        ["src/MarketplaceHub.Api/Realtime/OperationsHub.cs"] = 2,
        ["src/MarketplaceHub.Api/Realtime/OperationsRealtimeBroadcaster.cs"] = 2,
        ["src/MarketplaceHub.Api/Security/AuthAudit.cs"] = 1,
        ["src/MarketplaceHub.Api/Security/AuthEndpoints.cs"] = 27,
        ["src/MarketplaceHub.Api/Security/SessionAuthMiddleware.cs"] = 2,
        ["src/MarketplaceHub.Api/Settings/OffsiteBackupEndpoints.cs"] = 4,
        ["src/MarketplaceHub.Api/Settings/SettingsEndpoints.cs"] = 11,
        // 18 since the security package (merged 9 Dec 2026): RefuseAsync, the role guard of the member actions, reads the
        // memberships with the endpoint's own context (reported to the manager; a service move is a follow-up).
        ["src/MarketplaceHub.Api/Settings/UserManagementEndpoints.cs"] = 18,
        ["src/MarketplaceHub.Api/Settings/WorkspaceInvitationEndpoints.cs"] = 5,
        // Added by the security package after this guard was written (merged 9 Dec 2026, reported to the manager): the
        // tenant MFA policy and new sign-in notice sit next to the session middleware and the auth endpoints that already
        // read the identity tables directly. Moving them to an Infrastructure service is a follow-up, not a silent baseline.
        ["src/MarketplaceHub.Api/Security/ElevatedRoleMfaMiddleware.cs"] = 1,
        ["src/MarketplaceHub.Api/Security/NewSignInNotice.cs"] = 2,
        ["src/MarketplaceHub.Api/Security/TenantSecurityPolicy.cs"] = 2,
        ["src/MarketplaceHub.Api/Settings/SecurityPolicyEndpoints.cs"] = 2,
    };

    // The sanitised code keeps a plain string's letters; those are text, not a use.
    [GeneratedRegex("\"[^\"\\n]*\"", RegexOptions.CultureInvariant)]
    private static partial Regex PlainString();

    internal static Dictionary<string, int> Uses(IEnumerable<(string File, string Code)> files) =>
        files.Select(x => (x.File, Count: DbContextName().Matches(PlainString().Replace(x.Code, "\"\"")).Count)).Where(x => x.Count > 0).ToDictionary(x => x.File, x => x.Count, StringComparer.Ordinal);

    [Fact]
    public void No_new_AppDbContext_use_in_the_api() =>
        ArchitectureSource.AssertNotGrown(ArchitectureSource.Compare(Uses(ArchitectureSource.Files("src/MarketplaceHub.Api")), Allowed), nameof(ApiDbContextArchitectureTests),
            "an API endpoint calls a service (Infrastructure) instead of taking AppDbContext (ARC-004).", output);

    [Fact]
    public void The_scan_counts_code_and_not_comments_or_text()
    {
        var files = new[]
        {
            ("src/MarketplaceHub.Api/New/NewEndpoints.cs", ArchitectureSource.Code("static Task<IResult> Get(AppDbContext db) => db.X; // AppDbContext\nvar s = \"AppDbContext\";")),
            ("src/MarketplaceHub.Api/Security/AuthEndpoints.cs", ArchitectureSource.Code(string.Join("\n", Enumerable.Repeat("void M(AppDbContext db) { }", 28)))),
        };
        var found = Uses(files);
        Assert.Equal(1, found["src/MarketplaceHub.Api/New/NewEndpoints.cs"]);
        var ratchet = ArchitectureSource.Compare(found, Allowed);
        Assert.Equal(2, ratchet.Grown.Count);
        // Every other listed file has fewer here: printed, not a failure.
        Assert.Equal(Allowed.Count - 1, ratchet.Shrunk.Count);
        Assert.ThrowsAny<Exception>(() => ArchitectureSource.AssertNotGrown(ratchet, "Sample", "rule", output));
        ArchitectureSource.AssertNotGrown(ratchet with { Grown = [] }, "Sample", "rule", output);
    }
}
