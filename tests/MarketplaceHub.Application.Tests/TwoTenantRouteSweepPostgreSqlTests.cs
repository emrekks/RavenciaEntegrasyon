using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace MarketplaceHub.Application.Tests;

// Every address of the panel, called by the owner of one tenant with the ids of another (ARC-011). Two tenants have a row of every kind
// (TenantWorld), the same barcodes and order numbers, and every row of a tenant has that tenant's one id, so an id in an address always
// meets a row. The other tenant's texts may be in no answer, and no row of it may change. A new address is in the sweep by itself.
[Collection("postgres-integration")]
public sealed partial class TwoTenantRouteSweepPostgreSqlTests(TwoTenantRouteSweepPostgreSqlTests.World world, ITestOutputHelper output) : IClassFixture<TwoTenantRouteSweepPostgreSqlTests.World>
{
    private static readonly Guid Own = new("aaaaaaaa-0000-4000-8000-00000000000a");
    private static readonly Guid Other = new("bbbbbbbb-0000-4000-8000-00000000000b");
    private static readonly Guid Empty = new("cccccccc-0000-4000-8000-00000000000c");
    private const string OwnMark = "QAZQA", OtherMark = "QBZQB", EmptyMark = "QCZQC";

    // What an address needs in its texts to get as far as the data; every other text is TenantWorld.SharedKey.
    private static readonly Dictionary<string, Dictionary<string, string>> Given = new(StringComparer.Ordinal)
    {
        [""] = new() { ["password"] = ApiEndToEndFixture.Password, ["currentPassword"] = ApiEndToEndFixture.Password, ["platform"] = "TRENDYOL", ["resourceType"] = "ORDERS", ["frequency"] = "DAILY", ["mode"] = "FULL", ["dataType"] = "TEXT", ["categoryId"] = "1", ["categoryExternalId"] = "1", ["attributeIds"] = "1", ["jobType"] = "PRODUCT_SYNC" },
        ["POST /api/v1/products"] = new() { ["status"] = "ACTIVE" },
        ["POST /api/v1/products/bulk-status"] = new() { ["status"] = "ARCHIVED" },
        ["POST /api/v1/products/bulk-field"] = new() { ["field"] = "vatRate", ["value"] = "10" },
        ["POST /api/v1/products/bulk-field/preview"] = new() { ["field"] = "vatRate", ["value"] = "10" },
        ["POST /api/v1/products/bulk-update-jobs"] = new() { ["kind"] = "PRODUCT", ["fields"] = "TITLE" },
        ["POST /api/v1/products/update-preview"] = new() { ["fields"] = "TITLE" },
        ["POST /api/v1/products/{id:guid}/update-jobs"] = new() { ["fields"] = "TITLE" },
        ["POST /api/v1/products/stock-resend"] = new() { ["kind"] = "STOCK" },
        ["POST /api/v1/products/stock-resend/preview"] = new() { ["kind"] = "STOCK" },
        ["POST /api/v1/marketplace-comparisons/"] = new() { ["fields"] = "STOCK" },
        ["PUT /api/v1/invoice-workspace/manual-status"] = new() { ["status"] = "UPLOADED" },
        ["PUT /api/v1/invoices/{id:guid}/shopify-status"] = new() { ["status"] = "UPLOADED" },
        ["PUT /api/v1/orders/{id:guid}/shopify-status"] = new() { ["status"] = "PROCESSING" },
        ["POST /api/v1/returns/bulk-actions"] = new() { ["action"] = "APPROVE" },
        ["POST /api/v1/returns/{id:guid}/stock-dispositions"] = new() { ["disposition"] = "PASS" },
        ["PUT /api/v1/settings/users/{id:guid}/role"] = new() { ["role"] = "OPERATIONS" },
        ["POST /api/v1/files/product-media-url"] = new() { ["url"] = "https://cdn.example.com/a.jpg", ["mediaRole"] = "GALLERY" },
        ["POST /api/v1/connections/{connectionId:guid}/catalog-structure-runs"] = new() { ["mode"] = "PREVIEW" },
        ["POST /api/v1/connections/{connectionId:guid}/reference-sync-jobs"] = new() { ["resourceType"] = "BRANDS" },
        ["GET /api/v1/reports/payouts/lines"] = new() { ["q"] = TenantWorld.SharedKey },
        ["GET /api/v1/orders/product-image"] = new() { ["barcode"] = TenantWorld.SharedKey },
        ["GET /api/v1/connections/{connectionId:guid}/promotion-offers/{kind}"] = new() { ["kind"] = "PLUS" },
        ["DELETE /api/v1/connections/{connectionId:guid}/promotion-offers/{kind}"] = new() { ["kind"] = "PLUS" },
    };

    private static string Text(string route, string name) => Given.GetValueOrDefault(route)?.GetValueOrDefault(name) ?? Given[""].GetValueOrDefault(name) ?? TenantWorld.SharedKey;

    [PostgreSqlFact]
    public async Task No_read_shows_the_other_tenant()
    {
        var (problems, early) = (new List<string>(), new List<string>());
        using var session = await world.SignInAsync(OwnMark);
        foreach (var (method, pattern, endpoint) in Swept(world.Host!).Where(x => x.Method == "GET"))
            foreach (var (name, id) in new[] { ("other", Other), ("own", Own) })
            {
                var path = Address(method, pattern, endpoint, id);
                using var response = await session.SendAsync(new HttpRequestMessage(HttpMethod.Get, path));
                var body = await response.Content.ReadAsByteArrayAsync();
                if (name == "own" && !response.IsSuccessStatusCode) early.Add($"GET {pattern}");
                output.WriteLine($"{pattern} {name} {(int)response.StatusCode} {response.Content.Headers.ContentType?.MediaType} {body.Length} {(Contents(body).Any(text => text.Contains(name == "own" ? OwnMark : OtherMark, StringComparison.OrdinalIgnoreCase)) ? "MARK" : "-")} {(response.IsSuccessStatusCode ? "" : Beginning(body))}");
                if ((int)response.StatusCode == 500) problems.Add($"{pattern} ({name}): {(int)response.StatusCode} {Beginning(body)}");
                if (Contents(body).Any(text => text.Contains(OtherMark, StringComparison.OrdinalIgnoreCase))) problems.Add($"{pattern} ({name}): shows {OtherMark}");
            }
        problems.AddRange(Unlisted(early, "GET "));
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    // The counts, sums and lists of a tenant are the same with and without the other one in the database: what a text cannot show. Read twice
    // before the other tenant exists (what differs between the two moves by itself) and once after.
    [PostgreSqlFact]
    public async Task No_answer_changes_when_the_other_tenant_arrives()
    {
        var after = await world.ReadAllAsync(world.Host!);
        var problems = new List<string>();
        foreach (var (pattern, (status, values)) in after)
        {
            var (first, second) = (world.Before[0][pattern], world.Before[1][pattern]);
            if (first.Status != status) problems.Add($"{pattern}: {first.Status} became {status}");
            foreach (var path in first.Values.Keys.Union(values.Keys).Where(path => first.Values.GetValueOrDefault(path) == second.Values.GetValueOrDefault(path)))
                if (first.Values.GetValueOrDefault(path) != values.GetValueOrDefault(path)) problems.Add($"{pattern} {path}: {first.Values.GetValueOrDefault(path)} became {values.GetValueOrDefault(path)}");
        }
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    // An answer as path → value; a time is no value (it moves), a workbook is the text of its sheets.
    private static Dictionary<string, string> Flat(byte[] body, string? mediaType)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (mediaType is not ("application/json" or "application/problem+json"))
        {
            values[""] = string.Join("|", Contents(body).Skip(1).DefaultIfEmpty(Encoding.UTF8.GetString(body)).Select(text => Time().Replace(text, "")));
            return values;
        }
        void Walk(JsonElement element, string path)
        {
            if (element.ValueKind == JsonValueKind.Object) foreach (var property in element.EnumerateObject()) Walk(property.Value, $"{path}.{property.Name}");
            else if (element.ValueKind == JsonValueKind.Array) { values[$"{path}.length"] = element.GetArrayLength().ToString(CultureInfo.InvariantCulture); foreach (var (index, item) in element.EnumerateArray().Index()) Walk(item, $"{path}[{index}]"); }
            else if (element.ToString() is var text && !Time().IsMatch(text)) values[path] = text;
        }
        if (body.Length > 0) Walk(JsonDocument.Parse(body).RootElement, "");
        values.Remove(".correlationId");
        return values;
    }

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}(T[\d:.]+(Z|[+-]\d{2}:\d{2})?)?|\d{2}\.\d{2}\.\d{4}( \d{2}:\d{2}(:\d{2})?)?", RegexOptions.CultureInvariant)]
    private static partial Regex Time();

    // A write given the other tenant's ids: in the address and the body, then in the body alone (the address is the caller's own). No row of
    // the other tenant may change, and no row of the caller may point at it. The same call with the caller's own ids shows that the call
    // gets as far as the data. Whatever a call changed is put back before the next one.
    [PostgreSqlFact]
    public async Task No_write_touches_or_points_at_the_other_tenant()
    {
        var problems = new List<string>();
        // Some addresses take ten calls a minute from one session.
        var sessions = new List<Session>();
        for (var count = 0; count < 12; count++) sessions.Add(await world.SignInAsync(OwnMark));
        await using var ledger = await Ledger.TakeAsync(world.ConnectionString);
        var early = new List<string>();
        foreach (var (method, pattern, endpoint) in Swept(world.Host!).Where(x => x.Method is not ("GET" or "HEAD") && !x.Pattern.StartsWith("/api/v1/hooks/", StringComparison.Ordinal)))
        {
            var (answers, takesId) = (new List<string>(), false);
            foreach (var (name, address, body) in new[] { ("other", Other, Other), ("mixed", Own, Other), ("own", Own, Own) })
            {
                using var response = await SendAsync(sessions, () => new HttpRequestMessage(new HttpMethod(method), Address(method, pattern, endpoint, address)) { Content = Body($"{method} {pattern}", endpoint, body) });
                var answer = await response.Content.ReadAsByteArrayAsync();
                var (changed, foreign, pointing) = await ledger.CompareAsync();
                output.WriteLine($"{method} {pattern} {name} {(int)response.StatusCode} changed[{string.Join(",", changed)}] {(response.IsSuccessStatusCode ? "" : Beginning(answer))} BODY {(name == "own" ? await Body($"{method} {pattern}", endpoint, body)!.ReadAsStringAsync() : "")}");
                if ((int)response.StatusCode == 500) problems.Add($"{method} {pattern} ({name}): 500 {Beginning(answer)}");
                if (Contents(answer).Any(text => text.Contains(OtherMark, StringComparison.OrdinalIgnoreCase))) problems.Add($"{method} {pattern} ({name}): shows {OtherMark}");
                problems.AddRange(foreign.Select(table => $"{method} {pattern} ({name}): changed the other tenant's {table}"));
                problems.AddRange(pointing.Select(table => $"{method} {pattern} ({name}): the caller's {table} points at the other tenant"));
                if (changed.Count > 0) await ledger.PutBackAsync(changed);
                takesId |= pattern.Contains(":guid", StringComparison.Ordinal) || (await Body($"{method} {pattern}", endpoint, body)!.ReadAsStringAsync()).Contains(body.ToString(), StringComparison.Ordinal);
                answers.Add(response.IsSuccessStatusCode ? name : $"{(int)response.StatusCode} {Code().Match(Encoding.UTF8.GetString(answer)).Value}");
            }
            // The other tenant's id was refused like the caller's own: the call ended before it looked at a row.
            if (takesId && answers.Distinct(StringComparer.Ordinal).Count() == 1) early.Add($"{method} {pattern}");
        }
        problems.AddRange(Unlisted(early, "P", "D"));
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [GeneratedRegex("\"code\":\"[^\"]*\"", RegexOptions.CultureInvariant)]
    private static partial Regex Code();

    // The addresses the filler does not carry as far as a row, with what they wait for. The list only shrinks by itself: an address that gets
    // there has to leave it, a new one that does not has to be named (or given what it needs in Given or TenantWorld.Set).
    private static readonly Dictionary<string, string[]> EndsEarly = new(StringComparer.Ordinal)
    {
        ["Open to whoever holds the address, whatever the session; PublicAddressTenantPostgreSqlTests and PublicInvoiceLinkApiTests hold the tenant rule"] =
        [
            "GET /api/v1/public/invoice-documents/{token}/content", "GET /api/v1/public/invoice-documents/{token}/invoice.pdf", "GET /api/v1/public/manual-invoice-documents/{token}/content", "GET /api/v1/public/manual-invoice-documents/{token}/invoice.pdf",
            "GET /api/v1/public/product-media/{assetId:guid}/content", "GET /api/v1/public/product-media/{assetId:guid}/content-1800.jpg", "GET /api/v1/public/product-media/{assetId:guid}/content.jpg", "GET /api/v1/public/product-media/{assetId:guid}/content.png",
        ],
        ["A session step: the row is the session's or the user's own, no tenant's"] =
        [
            "POST /api/v1/auth/login", "POST /api/v1/auth/mfa/challenge", "POST /api/v1/auth/mfa/confirm", "DELETE /api/v1/auth/sessions/{id:guid}",
        ],
        ["The platform administrator's alone, whatever the role; PlatformTenantsPostgreSqlTests, PlatformTenantProblemsPostgreSqlTests, PlatformTenantOwnersPostgreSqlTests, PlatformContactPostgreSqlTests, WorkspacePackagesPostgreSqlTests, AdminNoticesPostgreSqlTests and SupportSessionPostgreSqlTests hold who gets in and what the answers name"] =
        [
            "GET /api/v1/platform/tenants/", "GET /api/v1/platform/tenants/{id:guid}", "POST /api/v1/platform/tenants/{id:guid}/close", "POST /api/v1/platform/tenants/{id:guid}/reopen",
            "POST /api/v1/platform/tenants/{id:guid}/owner", "POST /api/v1/platform/tenants/{id:guid}/owners/{userId:guid}/password-reset",
            "POST /api/v1/platform/tenants/{id:guid}/owners/{userId:guid}/mfa-reset", "POST /api/v1/platform/tenants/{id:guid}/owners/{userId:guid}/unlock", "PUT /api/v1/platform/tenants/{id:guid}/name", "GET /api/v1/platform/contact/",
            "GET /api/v1/platform/tenants/{id:guid}/stores/{connectionId:guid}/today", "POST /api/v1/platform/tenants/{id:guid}/notices",
            "GET /api/v1/platform/packages", "PUT /api/v1/platform/packages/{id:guid}", "PUT /api/v1/platform/tenants/{id:guid}/package",
            "GET /api/v1/platform/notifications/", "POST /api/v1/platform/notifications/read", "POST /api/v1/platform/notifications/unread", "POST /api/v1/platform/notifications/dismiss",
            // The caller's workspace is the installation's here: AdminServerSettingsPostgreSqlTests reads them all, and the queue of two firms.
            "GET /api/v1/platform/queue/lanes", "GET /api/v1/platform/queue/types", "GET /api/v1/platform/queue/types/failures", "GET /api/v1/platform/queue/states", "GET /api/v1/platform/queue/quota",
            "GET /api/v1/platform/queue/order-latency", "GET /api/v1/release-notes/owner", "GET /api/v1/settings/alert-email/", "GET /api/v1/settings/offsite-backup/",
            "GET /api/v1/platform/tenants/{id:guid}/export", "POST /api/v1/platform/tenants/{id:guid}/deletion", "POST /api/v1/platform/tenants/{id:guid}/deletion/cancel",
            "POST /api/v1/platform/tenants/{id:guid}/support-session",
        ],
        ["An installation that names no workspace as its own has no packages; TenantQuotaPostgreSqlTests holds that a workspace reads its own alone"] =
        [
            "GET /api/v1/settings/package/",
        ],
        ["Takes an uploaded file"] =
        [
            "POST /api/v1/connections/{connectionId:guid}/ad-reports", "POST /api/v1/connections/{connectionId:guid}/commission-tariffs", "POST /api/v1/connections/{connectionId:guid}/promotion-offers", "POST /api/v1/invoices/{id:guid}/documents/manual",
        ],
        ["For a store of another marketplace than the one the id names (Trendyol)"] =
        [
            "GET /api/v1/connections/{id:guid}/n11-shipment-templates", "GET /api/v1/orders/{id:guid}/finance", "GET /api/v1/shipments/{id:guid}/changeable-cargo-companies", "DELETE /api/v1/connections/{id:guid}/hepsiburada-listing-page-probe",
            "POST /api/v1/connections/{id:guid}/hepsiburada-listing-page-probe", "POST /api/v1/connections/{id:guid}/pttavm-rest-probe",
            "GET /api/v1/connections/{id:guid}/order-costs", "PUT /api/v1/connections/{id:guid}/order-costs",
        ],
        ["Needs a marketplace answer, a store set up for it or a reference list that has been read"] =
        [
            "GET /api/v1/orders/product-image", "GET /api/v1/reference-data/brands/lookup", "GET /api/v1/reference-data/brands/search", "GET /api/v1/reference-data/brands/summary", "GET /api/v1/reference-data/categories",
            "GET /api/v1/reference-data/categories/{categoryId}/attributes/{attributeId}/values", "GET /api/v1/reference-data/categories/{externalId}/attributes", "GET /api/v1/returns/{id:guid}/rejection-reasons",
            "POST /api/v1/connections/{connectionId:guid}/sale-status-jobs", "PUT /api/v1/connections/{id:guid}/external-write-group", "PUT /api/v1/connections/{id:guid}/sync-policies/{resourceType}",
        ],
        ["Needs a row in a state the filler does not have"] =
        [
            "DELETE /api/v1/connections/{connectionId:guid}/attribute-defaults/{externalAttributeId}", "DELETE /api/v1/connections/{connectionId:guid}/promotion-offers/{kind}",
            "GET /api/v1/connections/{id:guid}/first-send",
            "GET /api/v1/connections/full-stock-reconcile/runs/{runId:guid}/missing-preview", "GET /api/v1/connections/full-stock-reconcile/runs/{runId:guid}/resume-preview",
            "GET /api/v1/connections/{connectionId:guid}/promotion-offers/{kind}", "GET /api/v1/invoice-workspace/orders/{orderId:guid}/old-invoice", "GET /api/v1/jobs/{id:guid}/read-records",
            "GET /api/v1/jobs/{id:guid}/read-records/export.xlsx", "POST /api/v1/connections/full-stock-reconcile/runs", "POST /api/v1/invoice-workspace/orders/{orderId:guid}/confirm-marketplace-delivered",
            "POST /api/v1/invoice-workspace/orders/{orderId:guid}/confirm-no-remote-invoice", "POST /api/v1/invoice-workspace/orders/{orderId:guid}/replace-cancelled-invoice",
            "POST /api/v1/invoice-workspace/orders/{orderId:guid}/use-old-invoice", "POST /api/v1/invoices", "POST /api/v1/products", "POST /api/v1/returns/bulk-actions",
            "POST /api/v1/shipments/{id:guid}/instant-cargo-provider",
        ],
        ["Refuses a body whose ids are all the same"] =
        [
            "POST /api/v1/catalog/product-tags/assignments",
        ],
    };

    private static IEnumerable<string> Unlisted(List<string> early, params string[] verbs)
    {
        var listed = EndsEarly.Values.SelectMany(x => x).Where(x => verbs.Any(verb => x.StartsWith(verb, StringComparison.Ordinal))).ToList();
        return early.Except(listed, StringComparer.Ordinal).Select(x => $"{x}: ends before it looks at a row; give it what it needs or name it in {nameof(EndsEarly)}")
            .Concat(listed.Except(early, StringComparer.Ordinal).Select(x => $"{x}: gets as far as a row now; remove it from {nameof(EndsEarly)}"));
    }

    private static async Task<HttpResponseMessage> SendAsync(List<Session> sessions, Func<HttpRequestMessage> make)
    {
        for (var turn = 0; ; turn++)
        {
            using var request = make();
            request.Headers.Add("X-CSRF-TOKEN", sessions[0].Csrf);
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            request.Headers.TryAddWithoutValidation("If-Match", "\"v1\"");
            var response = await sessions[0].SendAsync(request);
            if (response.StatusCode != HttpStatusCode.TooManyRequests || turn == sessions.Count) return response;
            response.Dispose();
            sessions.Add(sessions[0]);
            sessions.RemoveAt(0);
        }
    }

    [PostgreSqlFact]
    public async Task No_read_fails_for_a_tenant_without_data()
    {
        var problems = new List<string>();
        using var session = await world.SignInAsync(EmptyMark);
        foreach (var (_, pattern, endpoint) in Swept(world.Host!).Where(x => x.Method == "GET"))
        {
            using var response = await session.SendAsync(new HttpRequestMessage(HttpMethod.Get, Address("GET", pattern, endpoint, Empty)));
            if ((int)response.StatusCode >= 500) problems.Add($"{pattern}: {(int)response.StatusCode}");
        }
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    // A store's password and its webhook secret, readable for the server as on live, are in no answer: neither the words nor what is stored.
    [PostgreSqlFact]
    public async Task No_read_shows_a_stores_password()
    {
        const string secret = "SIFREXQXQ";
        var problems = new List<string>();
        await using var scope = world.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var protection = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>();
        using var part = db.ServeTenant(Own);
        var payload = JsonSerializer.Serialize(new[] { "ApiKey", "ApiSecret", "AccessToken", "RefreshToken", "ClientSecret", "Username", "Password", "HeaderName" }.ToDictionary(name => name, name => $"{secret}{name}"));
        var credential = await db.PlatformCredentials.AsNoTracking().SingleAsync(x => x.TenantId == Own && x.ConnectionId == Own);
        var webhook = await db.WebhookSubscriptions.AsNoTracking().SingleAsync(x => x.TenantId == Own && x.ConnectionId == Own);
        var stored = BoundSecret.ProtectForConnection(protection.CreateProtector(BoundSecret.CredentialPurpose), Own, Own, payload);
        var verifier = BoundSecret.ProtectForConnection(protection.CreateProtector("MarketplaceHub.WebhookVerifier.v1"), Own, Own, payload);
        async Task PutAsync(string credentialPayload, string verifierSecret)
        {
            await db.PlatformCredentials.Where(x => x.TenantId == Own && x.Id == credential.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.ProtectedPayload, credentialPayload));
            await db.WebhookSubscriptions.Where(x => x.TenantId == Own && x.Id == webhook.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.ProtectedVerifierSecret, verifierSecret));
        }
        await PutAsync(stored, verifier);
        try
        {
            using var session = await world.SignInAsync(OwnMark);
            foreach (var (_, pattern, endpoint) in Swept(world.Host!).Where(x => x.Method == "GET"))
            {
                using var response = await session.SendAsync(new HttpRequestMessage(HttpMethod.Get, Address("GET", pattern, endpoint, Own)));
                var texts = Contents(await response.Content.ReadAsByteArrayAsync()).ToList();
                if (texts.Any(text => text.Contains(secret, StringComparison.OrdinalIgnoreCase))) problems.Add($"{pattern}: shows a password");
                if (texts.Any(text => text.Contains(stored[..40], StringComparison.Ordinal) || text.Contains(verifier[..40], StringComparison.Ordinal))) problems.Add($"{pattern}: shows a stored secret");
            }
        }
        finally { await PutAsync(credential.ProtectedPayload, webhook.ProtectedVerifierSecret); }
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    private static IEnumerable<(string Method, string Pattern, RouteEndpoint Endpoint)> Swept(ApiTestHost host) =>
        ApiRouteTable.Routes(host).Where(route => route.Pattern.StartsWith("/api/v1/", StringComparison.Ordinal) && route.Method != "*");

    // The address with the id wherever it takes one, and with every id its query takes.
    private static string Address(string method, string pattern, RouteEndpoint endpoint, Guid id)
    {
        var route = $"{method} {pattern}";
        var path = Regex.Replace(pattern, @"\{(?<name>\w+)(?<rest>[^}]*)\}", match => match.Groups["rest"].Value.Contains(":guid", StringComparison.Ordinal) ? id.ToString() : Uri.EscapeDataString(Text(route, match.Groups["name"].Value)));
        var query = new List<string>();
        foreach (var parameter in endpoint.Metadata.OfType<MethodInfo>().FirstOrDefault()?.GetParameters() ?? [])
        {
            if (pattern.Contains($"{{{parameter.Name}", StringComparison.OrdinalIgnoreCase)) continue;
            var plain = Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType;
            if (plain == typeof(Guid)) query.Add($"{parameter.Name}={id}");
            else if (plain == typeof(Guid[])) query.Add($"{parameter.Name}={id}");
            else if (plain == typeof(string) && (Given.GetValueOrDefault(route)?.ContainsKey(parameter.Name!) == true || Given[""].ContainsKey(parameter.Name!) || new NullabilityInfoContext().Create(parameter).ReadState == NullabilityState.NotNull && !parameter.HasDefaultValue)) query.Add($"{parameter.Name}={Uri.EscapeDataString(Text(route, parameter.Name!))}");
        }
        return query.Count == 0 ? path : $"{path}?{string.Join("&", query)}";
    }

    private static string Beginning(byte[] body) => Encoding.UTF8.GetString(body) is { Length: > 300 } text ? text[..300] : Encoding.UTF8.GetString(body);

    // A body of the type the address takes, with the id wherever it takes one.
    private static HttpContent? Body(string route, RouteEndpoint endpoint, Guid id)
    {
        if (endpoint.Metadata.GetMetadata<IAcceptsMetadata>() is not { RequestType: { } type }) return new StringContent("{}", Encoding.UTF8, "application/json");
        return new StringContent((Value(route, type, "", id, 0) ?? new JsonObject()).ToJsonString(), Encoding.UTF8, "application/json");
    }

    private static JsonNode? Value(string route, Type type, string name, Guid id, int depth)
    {
        var plain = Nullable.GetUnderlyingType(type) ?? type;
        if (plain == typeof(Guid)) return id.ToString();
        if (plain == typeof(string)) return Text(route, name);
        if (plain == typeof(bool)) return true;
        if (plain == typeof(DateTimeOffset) || plain == typeof(DateTime)) return DateTimeOffset.UtcNow.ToString("O");
        if (plain == typeof(DateOnly)) return DateOnly.FromDateTime(DateTime.UtcNow).ToString("O");
        if (plain.IsEnum) return Enum.GetNames(plain)[0];
        if (plain.IsPrimitive || plain == typeof(decimal)) return 1;
        if (plain == typeof(JsonElement) || plain == typeof(JsonNode) || plain == typeof(JsonObject) || plain == typeof(object)) return new JsonObject();
        if (depth > 7) return null;
        var enumerable = plain.GetInterfaces().Append(plain).Where(x => x.IsGenericType).ToList();
        if (enumerable.FirstOrDefault(x => x.GetGenericTypeDefinition() is var open && (open == typeof(IReadOnlyDictionary<,>) || open == typeof(IDictionary<,>))) is { } map)
            return new JsonObject { [map.GetGenericArguments()[0] == typeof(Guid) ? id.ToString() : TenantWorld.SharedKey] = Value(route, map.GetGenericArguments()[1], name, id, depth + 1) };
        if (enumerable.FirstOrDefault(x => x.GetGenericTypeDefinition() == typeof(IEnumerable<>)) is { } list) return new JsonArray(Value(route, list.GetGenericArguments()[0], name, id, depth + 1));
        var body = new JsonObject();
        foreach (var property in plain.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(property => property.GetIndexParameters().Length == 0))
            body[JsonNamingPolicy.CamelCase.ConvertName(property.Name)] = Value(route, property.PropertyType, JsonNamingPolicy.CamelCase.ConvertName(property.Name), id, depth + 1);
        return body;
    }

    // The texts an answer holds: its bytes, and the files inside a workbook.
    private static IEnumerable<string> Contents(byte[] body)
    {
        yield return Encoding.UTF8.GetString(body);
        if (body is not [(byte)'P', (byte)'K', ..]) yield break;
        using var archive = new ZipArchive(new MemoryStream(body), ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            yield return reader.ReadToEnd();
        }
    }

    public sealed class World : IAsyncLifetime
    {
        private string? admin;
        private readonly string database = $"mh_tenant_sweep_{Guid.NewGuid():N}"[..40];
        internal ApiTestHost? Host { get; private set; }
        internal string ConnectionString { get; private set; } = "";

        public async Task InitializeAsync()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION"))) return;
            var own = new NpgsqlConnectionStringBuilder(PostgreSqlTenantIsolationFixture.ConnectionString());
            admin = new NpgsqlConnectionStringBuilder(own.ConnectionString) { Database = "postgres", Pooling = false }.ConnectionString;
            own.Database = database;
            ConnectionString = own.ConnectionString;
            await ExecuteAsync(admin, $"CREATE DATABASE \"{database}\"");
            await using (var db = TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(own.ConnectionString).Options))
            {
                await db.Database.MigrateAsync();
                await TenantWorld.SeedAsync(db, DateTimeOffset.UtcNow, new(Own, OwnMark));
                // The installation's own workspace: what only it may call is swept as well (HostWorkspace).
                await HostMarker.SetAsync(db, Own);
                var now = DateTimeOffset.UtcNow;
                db.Tenants.Add(new Tenant { Id = Empty, Code = "empty", DisplayName = "Empty", CreatedAt = now, UpdatedAt = now });
                db.Users.Add(new ApplicationUser { Id = Empty, UserName = $"{EmptyMark}@example.invalid", NormalizedUserName = $"{EmptyMark}@EXAMPLE.INVALID", Email = $"{EmptyMark}@example.invalid", NormalizedEmail = $"{EmptyMark}@EXAMPLE.INVALID", DisplayName = "Empty", SecurityStamp = "x", CreatedAt = now, UpdatedAt = now });
                db.TenantMemberships.Add(new TenantMembership { Id = Empty, TenantId = Empty, UserId = Empty, Role = MembershipRole.Owner, CreatedAt = now, UpdatedAt = now });
                await db.SaveChangesAsync();
            }
            // The panel before the other tenant is there; a host of its own, so nothing it keeps in memory answers later.
            using (var alone = new SweepHost(own.ConnectionString))
            {
                await FinishAsync(alone, Own, OwnMark);
                await FinishAsync(alone, Empty, EmptyMark);
                for (var pass = 0; pass < 2; pass++) Before.Add(await ReadAllAsync(alone));
            }
            await using (var db = TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(own.ConnectionString).Options))
                await TenantWorld.SeedAsync(db, DateTimeOffset.UtcNow, new(Other, OtherMark));
            Host = new SweepHost(own.ConnectionString);
            await FinishAsync(Host, Own, OwnMark);
            await FinishAsync(Host, Other, OtherMark);
        }

        internal List<Dictionary<string, (int Status, Dictionary<string, string> Values)>> Before { get; } = [];

        internal async Task<Dictionary<string, (int Status, Dictionary<string, string> Values)>> ReadAllAsync(ApiTestHost host)
        {
            using var session = await SignInAsync(OwnMark, host);
            var answers = new Dictionary<string, (int, Dictionary<string, string>)>(StringComparer.Ordinal);
            // The sign-ins themselves are in the auth addresses.
            foreach (var (_, pattern, endpoint) in Swept(host).Where(x => x.Method == "GET" && !x.Pattern.StartsWith("/api/v1/auth/", StringComparison.Ordinal)))
            {
                using var response = await session.SendAsync(new HttpRequestMessage(HttpMethod.Get, Address("GET", pattern, endpoint, Own)));
                answers[pattern] = ((int)response.StatusCode, Flat(await response.Content.ReadAsByteArrayAsync(), response.Content.Headers.ContentType?.MediaType));
            }
            return answers;
        }

        // A password, and a stored file where the tenant has a row for one.
        private static async Task FinishAsync(ApiTestHost host, Guid id, string mark)
        {
            await using var scope = host.Services.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var user = await store.Users.SingleAsync(x => x.Id == id);
            user.ForcePasswordChange = false;
            user.PasswordHash ??= scope.ServiceProvider.GetRequiredService<IPasswordHasher<ApplicationUser>>().HashPassword(user, ApiEndToEndFixture.Password);
            if (!await store.UserSecurities.AnyAsync(x => x.UserId == id)) store.UserSecurities.Add(new UserSecurity { UserId = id, TotpState = TotpState.Disabled });
            await store.SaveChangesAsync();
            await store.FileAssets.AcrossTenants("FileAsset@TwoTenantRouteSweepPostgreSqlTests.FinishAsync").Where(x => x.TenantId == id)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.RelativePath, $"{id:N}/{mark}.jpg").SetProperty(x => x.Classification, "PRODUCT_MEDIA").SetProperty(x => x.MimeType, "image/jpeg").SetProperty(x => x.Status, "ACTIVE"));
            var folder = Directory.CreateDirectory(Path.Combine(host.Services.GetRequiredService<IConfiguration>()["Storage:Root"]!, id.ToString("N"))).FullName;
            await File.WriteAllTextAsync(Path.Combine(folder, $"{mark}.jpg"), $"{mark} file");
        }

        // The cookies are sent by hand: an address that signs out or in again does not change the caller.
        internal async Task<Session> SignInAsync(string mark, ApiTestHost? host = null)
        {
            var client = (host ?? Host!).CreateClient(new() { HandleCookies = false });
            client.DefaultRequestHeaders.Add(ApiTestHost.ClientAddressHeader, $"198.19.0.{Interlocked.Increment(ref networks)}");
            using var start = await client.GetAsync("/api/v1/auth/csrf");
            var csrf = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
            client.DefaultRequestHeaders.Add("Cookie", Cookies(start));
            using var signIn = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email = $"{mark}@example.invalid", password = ApiEndToEndFixture.Password }));
            Assert.True(signIn.IsSuccessStatusCode, await signIn.Content.ReadAsStringAsync());
            var session = Cookies(signIn);
            client.DefaultRequestHeaders.Remove("Cookie");
            client.DefaultRequestHeaders.Add("Cookie", $"{Cookies(start)}; {session}");
            return new(client, csrf);
        }

        // The owner of one tenant as the platform administrator looking at another one's panel (SupportSessionService).
        internal async Task<Session> LookAtAsync(string mark, Guid own, Guid firm)
        {
            var session = await SignInAsync(mark);
            await using var scope = Host!.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (!await db.PlatformAdministrators.AnyAsync(row => row.UserId == own)) db.PlatformAdministrators.Add(new PlatformAdministrator { UserId = own, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            Host.Services.GetRequiredService<IConfiguration>()[SupportSessionService.EnabledKey] = "true";
            var asked = await db.UserSessions.AcrossTenants("UserSession@TwoTenantRouteSweepPostgreSqlTests.LookAtAsync").Where(row => row.UserId == own && row.SupportOfSessionId == null).OrderByDescending(row => row.IssuedAt).FirstAsync();
            var (outcome, token) = await scope.ServiceProvider.GetRequiredService<SupportSessionService>().EnterAsync(firm, own, asked.Id, asked.SessionVersion, TimeSpan.FromMinutes(15), "sweep", default);
            Assert.Equal(PlatformSupportEntry.Done, outcome);
            var kept = session.Client.DefaultRequestHeaders.GetValues("Cookie").Single().Split("; ").Where(cookie => !cookie.StartsWith($"{MarketplaceHub.Api.Security.SessionAuthMiddleware.PilotLocalCookieName}=", StringComparison.Ordinal));
            session.Client.DefaultRequestHeaders.Remove("Cookie");
            session.Client.DefaultRequestHeaders.Add("Cookie", string.Join("; ", kept.Append($"{MarketplaceHub.Api.Security.SessionAuthMiddleware.PilotLocalCookieName}={token}")));
            return session;
        }

        private int networks;

        private static string Cookies(HttpResponseMessage response) => string.Join("; ", response.Headers.GetValues("Set-Cookie").Select(value => value.Split(';')[0]));

        public async Task DisposeAsync()
        {
            Host?.Dispose();
            if (admin is not null) await ExecuteAsync(admin, $"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)");
        }

        private static async Task ExecuteAsync(string connectionString, string sql)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    // Every table as it was: which of them a call changed, whose rows, and the way back.
    private sealed class Ledger(NpgsqlConnection connection, string statement, Dictionary<string, string> columns) : IAsyncDisposable
    {
        private Dictionary<string, (string Rows, string Foreign, long Pointing)> kept = [];

        public static async Task<Ledger> TakeAsync(string connectionString)
        {
            var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString) { CommandTimeout = 120 }.ConnectionString);
            await connection.OpenAsync();
            var tables = new List<(string Name, bool Tenant, bool User, string Columns)>();
            await using (var command = new NpgsqlCommand("""
                SELECT c.oid::regclass::text, bool_or(a.attname = 'TenantId'), bool_or(a.attname = 'UserId'), string_agg(quote_ident(a.attname), ',') FILTER (WHERE a.attgenerated = '') FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
                WHERE c.relkind IN ('r', 'p') AND NOT c.relispartition AND n.nspname NOT IN ('pg_catalog', 'information_schema', 'public') GROUP BY c.oid ORDER BY 1
                """, connection))
            await using (var reader = await command.ExecuteReaderAsync())
                while (await reader.ReadAsync()) tables.Add((reader.GetString(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetString(3)));
            await RunAsync(connection, "CREATE SCHEMA IF NOT EXISTS kept;" + string.Join(";", tables.Select(table => $"CREATE TABLE kept.\"{table.Name}\" AS SELECT * FROM {table.Name}")));
            string Owned(string table, bool tenant, bool user) => tenant ? $"x.\"TenantId\" = '{Other}'" : user ? $"x.\"UserId\" = '{Other}'" : table is "iam.users" or "iam.tenants" ? $"x.\"Id\" = '{Other}'" : "false";
            var ledger = new Ledger(connection, string.Join(" UNION ALL ", tables.Select(table => $"""
                SELECT '{table.Name}', coalesce(md5(string_agg(x::text, '|' ORDER BY x::text)), ''), coalesce(md5(string_agg(x::text, '|' ORDER BY x::text) FILTER (WHERE {Owned(table.Name, table.Tenant, table.User)})), ''),
                  count(*) FILTER (WHERE {(table.Tenant && table.Name != "ops.api_idempotency_records" ? $"x.\"TenantId\" = '{Own}'" : "false")} AND x::text LIKE '%{Other}%') FROM {table.Name} x
                """)), tables.ToDictionary(table => table.Name, table => table.Columns));
            ledger.kept = await ledger.ReadAsync();
            return ledger;
        }

        public async Task<(List<string> Changed, List<string> Foreign, List<string> Pointing)> CompareAsync()
        {
            var now = await ReadAsync();
            return ([.. now.Where(x => x.Value.Rows != kept[x.Key].Rows).Select(x => x.Key)], [.. now.Where(x => x.Value.Foreign != kept[x.Key].Foreign).Select(x => x.Key)], [.. now.Where(x => x.Value.Pointing > kept[x.Key].Pointing).Select(x => x.Key)]);
        }

        public Task PutBackAsync(IEnumerable<string> tables) =>
            RunAsync(connection, "BEGIN; SET LOCAL session_replication_role = replica;" + string.Concat(tables.Select(table => $"DELETE FROM {table}; INSERT INTO {table} ({columns[table]}) OVERRIDING SYSTEM VALUE SELECT {columns[table]} FROM kept.\"{table}\";")) + "COMMIT;");

        private async Task<Dictionary<string, (string Rows, string Foreign, long Pointing)>> ReadAsync()
        {
            var rows = new Dictionary<string, (string Rows, string Foreign, long Pointing)>(StringComparer.Ordinal);
            await using var command = new NpgsqlCommand(statement, connection);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) rows[reader.GetString(0)] = (reader.GetString(1), reader.GetString(2), reader.GetInt64(3));
            return rows;
        }

        private static async Task RunAsync(NpgsqlConnection connection, string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await RunAsync(connection, "DROP SCHEMA kept CASCADE");
            await connection.DisposeAsync();
        }
    }

    internal sealed record Session(HttpClient Client, string Csrf) : IDisposable
    {
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request) => Client.SendAsync(request);
        public void Dispose() => Client.Dispose();
    }

    private sealed class SweepHost(string connectionString) : ApiTestHost(connectionString)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting(TenantIsolationChecks.ScopeRequiredKey, "enforce");
            builder.UseSetting("RateLimits:PerNetworkPerMinute", "1000000");
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigureAll<HttpClientFactoryOptions>(options => options.HttpMessageHandlerBuilderActions.Add(handler => handler.PrimaryHandler = new Unavailable()));
                // First, so its step stands outside the support session's own barrier and sees what that one stops.
                services.Insert(0, ServiceDescriptor.Singleton<IHttpMessageHandlerBuilderFilter>(new Stopped()));
            });
        }
    }

    private sealed class Stopped : IHttpMessageHandlerBuilderFilter
    {
        public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) => builder =>
        {
            next(builder);
            builder.AdditionalHandlers.Insert(0, new Step());
        };

        private sealed class Step : DelegatingHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (SupportView.IsOpen) Unavailable.Asked.Enqueue($"{request.Method} {request.RequestUri?.Host}{request.RequestUri?.AbsolutePath}");
                return base.SendAsync(request, cancellationToken);
            }
        }
    }

    private sealed class Unavailable : HttpMessageHandler
    {
        public static readonly System.Collections.Concurrent.ConcurrentQueue<string> Asked = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Enqueue($"{request.Method} {request.RequestUri?.Host}{request.RequestUri?.AbsolutePath}");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { RequestMessage = request });
        }
    }
}
