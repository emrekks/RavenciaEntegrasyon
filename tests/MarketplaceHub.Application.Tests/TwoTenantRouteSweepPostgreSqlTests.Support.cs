using System.Net;
using System.Text;
using MarketplaceHub.Api.Common;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Every address of the panel once more, called by the platform administrator looking at a firm's panel (SupportSessionMiddleware): he sees the
// firm and nothing of his own workspace, no row changes, no marketplace is asked; only the settings OpenSettings names are saved, in the firm
// alone. A new address is in the sweep by itself: a new write is closed, and a new read that writes on its side fails here.
public sealed partial class TwoTenantRouteSweepPostgreSqlTests
{
    // What a look moves in the database: the session's own idle clock.
    private const string Sessions = "iam.user_sessions";

    // The reads closed to him: his own account's, the Admin Paneli's, those that ask a marketplace, and lists as a file.
    private static readonly string[] ClosedReads =
    [
        "GET /api/v1/auth/invitations/", "GET /api/v1/auth/security-status", "GET /api/v1/auth/sessions",
        "GET /api/v1/platform/contact/", "GET /api/v1/platform/notifications/", "GET /api/v1/platform/packages",
        "GET /api/v1/platform/queue/lanes", "GET /api/v1/platform/queue/order-latency", "GET /api/v1/platform/queue/quota", "GET /api/v1/platform/queue/states",
        "GET /api/v1/platform/queue/types", "GET /api/v1/platform/queue/types/failures", "GET /api/v1/release-notes/owner", "GET /api/v1/settings/offsite-backup/", "GET /api/v1/platform/tenants/", "GET /api/v1/platform/tenants/{id:guid}", "GET /api/v1/platform/tenants/{id:guid}/stores/{connectionId:guid}/today", "GET /api/v1/platform/tenants/{id:guid}/export",
        "GET /api/v1/connections/{id:guid}/instant-notifications", "GET /api/v1/connections/{id:guid}/n11-shipment-templates", "GET /api/v1/orders/{id:guid}/finance", "GET /api/v1/returns/{id:guid}/audits",
        "GET /api/v1/returns/{id:guid}/rejection-reasons", "GET /api/v1/returns/{id:guid}/return-shipment-companies", "GET /api/v1/shipments/{id:guid}/changeable-cargo-companies",
        "GET /api/v1/connections/full-stock-reconcile/preview.xlsx", "GET /api/v1/jobs/{id:guid}/changes/export.xlsx", "GET /api/v1/jobs/{id:guid}/read-records/export.xlsx",
        "GET /api/v1/marketplace-comparisons/{runId:guid}/export.xlsx", "GET /api/v1/products/transfer/export.xlsx",
    ];

    // The settings he may change, written out once more: whoever opens another one in SupportSettings says so here too.
    private static readonly string[] OpenSettings =
    [
        "PATCH /api/v1/connections/{id:guid}", "POST /api/v1/connections/{id:guid}/test-jobs",
        "PUT /api/v1/connections/{connectionId:guid}/full-stock-reconcile/schedule", "PUT /api/v1/connections/{id:guid}/active", "PUT /api/v1/connections/{id:guid}/cost-figures",
        "PUT /api/v1/connections/{id:guid}/credential", "PUT /api/v1/connections/{id:guid}/external-write-group", "PUT /api/v1/connections/{id:guid}/order-costs",
        "PUT /api/v1/connections/{id:guid}/sync-policies/{resourceType}", "PUT /api/v1/settings/appearance", "PUT /api/v1/settings/shipping-label", "PUT /api/v1/settings/shipping-label-templates",
    ];

    [PostgreSqlFact]
    public async Task A_support_session_reads_the_firm_alone_and_changes_nothing()
    {
        var (problems, closed, seen) = (new List<string>(), new List<string>(), 0);
        try
        {
            using var session = await world.LookAtAsync(OwnMark, Own, Other);
            await using var ledger = await Ledger.TakeAsync(world.ConnectionString);
            Unavailable.Asked.Clear();
            foreach (var (_, pattern, endpoint) in Swept(world.Host!).Where(x => x.Method == "GET"))
                foreach (var id in new[] { Other, Own })
                {
                    using var response = await session.SendAsync(new HttpRequestMessage(HttpMethod.Get, Address("GET", pattern, endpoint, id)));
                    var body = await response.Content.ReadAsByteArrayAsync();
                    output.WriteLine($"{pattern} {(int)response.StatusCode} {(response.IsSuccessStatusCode ? "" : Beginning(body))}");
                    // The server's own pages (its backup, the release notes) are closed by their own gate.
                    if (new[] { SupportSessionMiddleware.RefusedCode, "PERMISSION_DENIED" }.Any(Encoding.UTF8.GetString(body).Contains)) closed.Add($"GET {pattern}");
                    // What only the installation's own workspace has is the firm's own refusal (HostWorkspace).
                    else if ((int)response.StatusCode is >= 500 or 401 or 403 && !Encoding.UTF8.GetString(body).Contains("HOST_WORKSPACE_ONLY", StringComparison.Ordinal)) problems.Add($"{pattern}: {(int)response.StatusCode} {Beginning(body)}");
                    if (Contents(body).Any(text => text.Contains(OtherMark, StringComparison.OrdinalIgnoreCase))) seen++;
                    // His own name and address, and nothing else of his.
                    if (pattern != "/api/v1/auth/me" && Contents(body).Any(text => text.Contains(OwnMark, StringComparison.OrdinalIgnoreCase))) problems.Add($"{pattern}: shows {OwnMark}");
                    foreach (var asked in Unavailable.Asked) problems.Add($"{pattern}: asked {asked}");
                    Unavailable.Asked.Clear();
                }
            problems.AddRange((await ledger.CompareAsync()).Changed.Where(table => table != Sessions).Select(table => $"a read changed {table}"));
        }
        finally { await LeaveAsync(); }
        problems.AddRange(closed.Distinct().Except(ClosedReads).Select(route => $"{route}: closed, but not in {nameof(ClosedReads)}"));
        problems.AddRange(ClosedReads.Except(closed).Select(route => $"{route}: open, but in {nameof(ClosedReads)}"));
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        Assert.True(seen > 60, $"only {seen} answers showed the firm");
    }

    [PostgreSqlFact]
    public async Task Only_the_open_settings_pass_in_a_support_session()
    {
        Assert.Equal(OpenSettings.Order(StringComparer.Ordinal), SupportSettings.Open.Keys.Order(StringComparer.Ordinal));
        Assert.Empty(OpenSettings.Except(Swept(world.Host!).Select(x => $"{x.Method} {x.Pattern}")));
        var problems = new List<string>();
        var (refused, read) = (0, 0);
        try
        {
            using var session = await world.LookAtAsync(OwnMark, Own, Other);
            await using var ledger = await Ledger.TakeAsync(world.ConnectionString);
            Unavailable.Asked.Clear();
            foreach (var (method, pattern, endpoint) in Swept(world.Host!).Where(x => x.Method is not ("GET" or "HEAD")
                         && !x.Pattern.StartsWith("/api/v1/hooks/", StringComparison.Ordinal) && x.Pattern is not ("/api/v1/auth/logout" or "/api/v1/auth/support/end")))
                foreach (var id in new[] { Other, Own })
                {
                    using var request = new HttpRequestMessage(new HttpMethod(method), Address(method, pattern, endpoint, id)) { Content = Body($"{method} {pattern}", endpoint, id) };
                    request.Headers.Add("X-CSRF-TOKEN", session.Csrf);
                    request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                    request.Headers.TryAddWithoutValidation("If-Match", "\"v1\"");
                    using var response = await session.SendAsync(request);
                    var body = Beginning(await response.Content.ReadAsByteArrayAsync());
                    var (changed, firmRows, _) = await ledger.CompareAsync();
                    output.WriteLine($"{method} {pattern} {(int)response.StatusCode} changed[{string.Join(",", changed)}] {body}");
                    var reads = endpoint.Metadata.GetMetadata<WriteIdempotency>()?.Reason == WriteReasons.ReadOnly;
                    var setting = OpenSettings.Contains($"{method} {pattern}");
                    if (setting)
                    {
                        // Another workspace's store is not there for him, and only the firm's own rows move (the ledger's Foreign are Other's: here the firm he looks at).
                        if (id == Own && pattern.Contains("{", StringComparison.Ordinal) && response.StatusCode != HttpStatusCode.NotFound) problems.Add($"{method} {pattern}: {(int)response.StatusCode} {body} for his own store");
                        if ((int)response.StatusCode >= 500) problems.Add($"{method} {pattern}: {(int)response.StatusCode} {body}");
                        // The marketplace's request count is the whole installation's.
                        problems.AddRange(changed.Where(table => table != Sessions && !table.StartsWith("integration.rate_limit_", StringComparison.Ordinal)).Except(firmRows).Select(table => $"{method} {pattern}: changed {table} outside the firm"));
                        if (!SupportSettings.Open[$"{method} {pattern}"].Asks) foreach (var asked in Unavailable.Asked) problems.Add($"{method} {pattern}: asked {asked}");
                        Unavailable.Asked.Clear();
                        if (changed.Any(table => table != Sessions)) await ledger.PutBackAsync(changed.Where(table => table != Sessions));
                        continue;
                    }
                    if (reads) read++; else refused++;
                    if (reads ? (int)response.StatusCode >= 500 || body.Contains(SupportSessionMiddleware.RefusedCode, StringComparison.Ordinal)
                        : response.StatusCode != HttpStatusCode.TooManyRequests && !(response.StatusCode == HttpStatusCode.Forbidden && body.Contains(SupportSessionMiddleware.RefusedCode, StringComparison.Ordinal)))
                        problems.Add($"{method} {pattern}: {(int)response.StatusCode} {body}");
                    problems.AddRange(changed.Where(table => table != Sessions).Select(table => $"{method} {pattern}: changed {table}"));
                    foreach (var asked in Unavailable.Asked) problems.Add($"{method} {pattern}: asked {asked}");
                    Unavailable.Asked.Clear();
                    if (changed.Any(table => table != Sessions)) await ledger.PutBackAsync(changed.Where(table => table != Sessions));
                }
        }
        finally { await LeaveAsync(); }
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
        Assert.True(refused > 200 && read > 10, $"{refused} writes and {read} reads with a body");
    }

    // The other tests of the class know him as an owner alone.
    private async Task LeaveAsync()
    {
        await using var scope = world.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.PlatformAdministrators.Where(row => row.UserId == Own).ExecuteDeleteAsync();
        await db.UserSessions.AcrossTenants("UserSession@TwoTenantRouteSweepPostgreSqlTests.LeaveAsync").Where(row => row.UserId == Own && row.SupportOfSessionId != null).ExecuteDeleteAsync();
    }
}
