using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-004, third move, part a (11 Dec 2026): the invoice endpoints that took AppDbContext themselves (the hand-set invoice
// status, the hidden packages, the uploaded invoice document, the manual order documents and their delivery, the public
// document links, the document download and the enqueue routes' provider lookup) now call services. This class pins what
// each answers (status, the headers that matter, the body with ids and times masked) and what it leaves in the database
// (rows, versions, audit lines) through the real API pipeline on PostgreSQL. It was written and run green against the
// endpoints that still held the context; the move keeps every line. Another tenant's rows are present wherever a
// lookup could leak them (the tenant filter must stay).
[Collection("postgres-integration")]
public sealed partial class ApiDbContextMoveRound3aPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private const string PublicBaseUrl = "https://hub.ravencia-test.com/";

    [GeneratedRegex("[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", RegexOptions.CultureInvariant)]
    private static partial Regex Guids();

    [GeneratedRegex(@"\d{4}-\d\d-\d\dT[\d:.]+(Z|[+-]\d\d:\d\d)", RegexOptions.CultureInvariant)]
    private static partial Regex Times();

    [GeneratedRegex("[0-9A-F]{64}", RegexOptions.CultureInvariant)]
    private static partial Regex Hashes();

    private static string Masked(string body) => Hashes().Replace(Times().Replace(Guids().Replace(body, "<id>"), "<t>"), "<hash>");

    private WebApplicationFactory<SessionAuthMiddleware> Host() => fixture.Host!.WithWebHostBuilder(builder => builder.UseSetting("Marketplace:PublicBaseUrl", PublicBaseUrl));

    private sealed record Reply(HttpStatusCode Status, byte[] Bytes, HttpResponseHeaders Headers, HttpContentHeaders ContentHeaders)
    {
        public string Text => Encoding.UTF8.GetString(Bytes);
        public string Body => Masked(Text);
        public string Code => JsonDocument.Parse(Text).RootElement.GetProperty("code").GetString()!;
        public JsonElement Json => JsonDocument.Parse(Text).RootElement.Clone();
    }

    private static async Task<(HttpClient Client, string Csrf)> SignInAsync(WebApplicationFactory<SessionAuthMiddleware> host, ApiEndToEndFixture fixture, MembershipRole role)
    {
        var client = host.CreateClient();
        using var csrfResponse = await client.GetAsync("/api/v1/auth/csrf");
        var csrf = (await csrfResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        using var signIn = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email = fixture.Email(role), password = ApiEndToEndFixture.Password }));
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        return (client, csrf);
    }

    private static async Task<Reply> CallAsync(HttpClient client, string csrf, HttpMethod method, string path, object? json = null, HttpContent? content = null,
        string? key = null, long? ifMatch = null, bool withKey = true)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-CSRF-TOKEN", csrf);
        if (withKey) request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString());
        if (ifMatch is { } version) request.Headers.TryAddWithoutValidation("If-Match", $"\"v{version}\"");
        if (content is not null) request.Content = content;
        else if (json is not null) request.Content = JsonContent.Create(json);
        using var response = await client.SendAsync(request);
        return new Reply(response.StatusCode, await response.Content.ReadAsByteArrayAsync(), response.Headers, response.Content.Headers);
    }

    private static async Task<Reply> GetAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        return new Reply(response.StatusCode, await response.Content.ReadAsByteArrayAsync(), response.Headers, response.Content.Headers);
    }

    private async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> work)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private Task WithDbAsync(Func<AppDbContext, Task> work) => WithDbAsync(async db => { await work(db); return 0; });

    private static PlatformConnection Connection(Guid tenantId, string platform, string environment = "PRODUCTION", string settingsJson = "{}") => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platform,
        Environment = environment,
        DisplayName = $"{platform} r3a",
        ExternalStoreId = $"r3a-{Guid.NewGuid():N}",
        Status = "ACTIVE",
        ApiVersion = platform == "TRENDYOL_EFATURAM" ? "1.0.0" : "V1",
        SettingsJson = settingsJson
    };

    // One order of a tenant with its marketplace connection, one package, an E-Faturam provider and the legal profile and
    // policy an invoice needs.
    private sealed record World(Guid TenantId, PlatformConnection Market, PlatformConnection Provider, Order Order, ShipmentPackage Package, LegalEntityProfile Profile, InvoicePolicy Policy)
    {
        public Invoice? Invoice { get; set; }
    }

    private async Task<Guid> OtherTenantIdAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"r3a-{Guid.NewGuid():N}"[..30], DisplayName = "Other r3a", CreatedAt = now, UpdatedAt = now };
        await WithDbAsync(async db => { db.Tenants.Add(tenant); await db.SaveChangesAsync(); });
        return tenant.Id;
    }

    private async Task<World> SeedWorldAsync(string code, string platform = "TRENDYOL", Guid? tenantId = null, string derivedStatus = "DELIVERED", string providerEnvironment = "PRODUCTION",
        InvoiceStatus? invoiceStatus = null, string? manualInvoiceStatus = null, bool providerIsMarket = false, string marketSettings = "{}", string providerSettings = "{}")
    {
        var tenant = tenantId ?? fixture.TenantId;
        var now = DateTimeOffset.UtcNow;
        var market = Connection(tenant, platform, settingsJson: marketSettings);
        var provider = providerIsMarket ? market : Connection(tenant, "TRENDYOL_EFATURAM", providerEnvironment, providerSettings);
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            ConnectionId = market.Id,
            ExternalOrderId = $"{code}-{Guid.NewGuid():N}",
            OrderNumber = $"{code}-{Guid.NewGuid():N}",
            Currency = "TRY",
            GrossAmount = 120m,
            NetAmount = 120m,
            OrderedAt = now.AddDays(-3),
            LastRemoteModifiedAt = now.AddDays(-3),
            CustomerSnapshotJson = "{\"micro\":false}",
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = derivedStatus,
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        }.Derived();
        var package = new ShipmentPackage
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant,
            ConnectionId = market.Id,
            OrderId = order.Id,
            ExternalPackageId = $"{code}-pkg-{Guid.NewGuid():N}",
            GrossAmount = 120m,
            NetAmount = 120m,
            CargoProviderExternalId = "YKMP",
            Status = ShipmentPackageStatus.Delivered,
            RawStatus = "Delivered",
            StatusOccurredAt = now.AddDays(-1),
            MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown,
            ManualInvoiceStatus = manualInvoiceStatus,
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        };
        var profile = new LegalEntityProfile { Id = Guid.CreateVersion7(), TenantId = tenant, Title = code, ProtectedTaxId = "protected", MaskedTaxId = "E-Faturam", AddressSnapshotJson = "{}", ContactSnapshotJson = "{}", Status = "ACTIVE", CreatedAt = now, UpdatedAt = now };
        var policy = new InvoicePolicy { Id = Guid.CreateVersion7(), TenantId = tenant, ProviderConnectionId = provider.Id, TriggerState = "MANUAL_CONFIRMED", PackageScope = "SHIPMENT_PACKAGE", DueRule = "IMMEDIATE", RoundingRule = "LINE_HALF_AWAY_FROM_ZERO", AdjustmentRule = "REJECT_OVER_ONE_KURUS", CreatedAt = now, UpdatedAt = now };
        var world = new World(tenant, market, provider, order, package, profile, policy);
        if (invoiceStatus is { } status)
            world.Invoice = new Invoice
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant,
                OrderId = order.Id,
                PackageId = package.Id,
                OrderFiscalGuarded = true,
                ProviderConnectionId = provider.Id,
                LegalEntityProfileId = profile.Id,
                InvoicePolicyId = policy.Id,
                InvoiceType = "EARSIVFATURA",
                SequencePurpose = "SALE",
                Status = status,
                Currency = "TRY",
                TaxExclusiveTotal = 100m,
                TaxTotal = 20m,
                PayableTotal = 120m,
                Note = InvoiceAmounts.TurkishInvoiceNote(120m),
                IdempotencyKey = $"r3a:{Guid.NewGuid():N}",
                ExternalReference = $"remote-{Guid.NewGuid():N}",
                InvoiceNumber = "GIB2026000000001",
                IssuedAt = now.AddDays(-1),
                CreatedAt = now.AddDays(-1),
                UpdatedAt = now.AddDays(-1),
                Version = 1
            };
        await WithDbAsync(async db =>
        {
            db.PlatformConnections.Add(market);
            if (!providerIsMarket) db.PlatformConnections.Add(provider);
            db.Orders.Add(order);
            db.ShipmentPackages.Add(package);
            db.LegalEntityProfiles.Add(profile);
            db.InvoicePolicies.Add(policy);
            if (world.Invoice is not null) db.Invoices.Add(world.Invoice);
            await db.SaveChangesAsync();
        });
        return world;
    }

    // The audit lines of one action, of the given targets only (the tenant is shared by the tests of this class).
    private Task<List<AuditLog>> AuditAsync(Guid tenantId, string action, params Guid[] targets)
    {
        var ids = targets.Select(id => id.ToString("D")).ToArray();
        return WithDbAsync(db => db.AuditLogs.AsNoTracking().Where(x => x.TenantId == tenantId && x.Action == action && (ids.Length == 0 || ids.Contains(x.TargetId!))).OrderBy(x => x.Id).ToListAsync());
    }

    private static string AsJsonList(IEnumerable<Guid> ids) => JsonSerializer.Serialize(ids);

    // ---- Faturalar › Gizle / Göster (the hidden packages)

    [PostgreSqlFact]
    public async Task HiddenPackages_AreValidatedWrittenAndPrunedPerTenant()
    {
        using var host = Host();
        var own1 = await SeedWorldAsync("hid1");
        var own2 = await SeedWorldAsync("hid2");
        var other = await SeedWorldAsync("hid3", tenantId: await OtherTenantIdAsync());
        var (operations, csrf) = await SignInAsync(host, fixture, MembershipRole.Operations);
        var (readOnly, readOnlyCsrf) = await SignInAsync(host, fixture, MembershipRole.ReadOnly);
        using (operations)
        using (readOnly)
        {
            const string path = "/api/v1/invoice-workspace/hidden";
            var denied = await CallAsync(readOnly, readOnlyCsrf, HttpMethod.Put, path, new { packageIds = new[] { own1.Package.Id }, hidden = true });
            Assert.Equal(HttpStatusCode.Forbidden, denied.Status);
            Assert.Equal("PERMISSION_DENIED", denied.Code);
            var noKey = await CallAsync(operations, csrf, HttpMethod.Put, path, new { packageIds = new[] { own1.Package.Id }, hidden = true }, withKey: false);
            Assert.Equal(HttpStatusCode.BadRequest, noKey.Status);
            Assert.Equal("IDEMPOTENCY_KEY_REQUIRED", noKey.Code);

            var empty = await CallAsync(operations, csrf, HttpMethod.Put, path, new { packageIds = Array.Empty<Guid>(), hidden = true });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, empty.Status);
            Assert.Equal("INVOICE_WORKSPACE_PACKAGES_INVALID", empty.Code);
            var tooMany = await CallAsync(operations, csrf, HttpMethod.Put, path, new { packageIds = Enumerable.Range(0, 201).Select(_ => Guid.NewGuid()), hidden = true });
            Assert.Equal("INVOICE_WORKSPACE_PACKAGES_INVALID", tooMany.Code);
            var twice = await CallAsync(operations, csrf, HttpMethod.Put, path, new { packageIds = new[] { own1.Package.Id, own1.Package.Id }, hidden = true });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, twice.Status);
            Assert.Equal("INVOICE_WORKSPACE_PACKAGES_DUPLICATED", twice.Code);
            // Another tenant's package is not found, and the request writes nothing for the own one it came with.
            var foreign = await CallAsync(operations, csrf, HttpMethod.Put, path, new { packageIds = new[] { own1.Package.Id, other.Package.Id }, hidden = true });
            Assert.Equal(HttpStatusCode.NotFound, foreign.Status);
            Assert.Equal("RESOURCE_NOT_FOUND", foreign.Code);
            Assert.Equal("Seçilen fatura siparişlerinin bir kısmı bulunamadı.", foreign.Json.GetProperty("title").GetString());
            Assert.Null(await WithDbAsync(db => db.TenantSettings.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == fixture.TenantId && x.Key == "invoice-workspace-hidden-packages")));

            var hidden = await CallAsync(operations, csrf, HttpMethod.Put, path, new { packageIds = new[] { own1.Package.Id, own2.Package.Id }, hidden = true });
            Assert.Equal(HttpStatusCode.OK, hidden.Status);
            Assert.Equal("{\"hidden\":true,\"updatedCount\":2,\"hiddenCount\":2}", hidden.Text);
            var setting = await WithDbAsync(db => db.TenantSettings.AsNoTracking().SingleAsync(x => x.TenantId == fixture.TenantId && x.Key == "invoice-workspace-hidden-packages"));
            Assert.Equal(1, setting.Version);
            Assert.Equal(new[] { own1.Package.Id, own2.Package.Id }.Order(), JsonSerializer.Deserialize<List<Guid>>(setting.ValueJson)!.Order());

            // A package deleted since it was hidden is dropped from the setting when it is written again.
            var gone = Guid.NewGuid();
            await WithDbAsync(async db =>
            {
                var row = await db.TenantSettings.SingleAsync(x => x.TenantId == fixture.TenantId && x.Key == "invoice-workspace-hidden-packages");
                row.ValueJson = AsJsonList([own1.Package.Id, own2.Package.Id, gone]);
                await db.SaveChangesAsync();
            });
            var shown = await CallAsync(operations, csrf, HttpMethod.Put, path, new { packageIds = new[] { own1.Package.Id }, hidden = false });
            Assert.Equal(HttpStatusCode.OK, shown.Status);
            Assert.Equal("{\"hidden\":false,\"updatedCount\":1,\"hiddenCount\":1}", shown.Text);
            setting = await WithDbAsync(db => db.TenantSettings.AsNoTracking().SingleAsync(x => x.TenantId == fixture.TenantId && x.Key == "invoice-workspace-hidden-packages"));
            Assert.True(setting.Version >= 2);
            Assert.Equal([own2.Package.Id], JsonSerializer.Deserialize<List<Guid>>(setting.ValueJson));

            var hiddenAudit = await AuditAsync(fixture.TenantId, "INVOICE_WORKSPACE_PACKAGE_HIDDEN");
            Assert.Contains(hiddenAudit, x => x.TargetId == own1.Package.Id.ToString("D") && x.TargetType == "ShipmentPackage" && x.Reason == "HIDDEN");
            var shownAudit = await AuditAsync(fixture.TenantId, "INVOICE_WORKSPACE_PACKAGE_UNHIDDEN");
            var line = Assert.Single(shownAudit, x => x.TargetId == own1.Package.Id.ToString("D"));
            Assert.Equal("VISIBLE", line.Reason);
            Assert.False(await WithDbAsync(db => db.AuditLogs.AnyAsync(x => x.TargetId == other.Package.Id.ToString("D"))));
        }
    }

    // ---- Faturalar › Elle Fatura Durumu (Shopify, n11, PTT AVM and Pazarama packages)

    [PostgreSqlFact]
    public async Task WorkspaceManualStatus_IsValidatedWrittenPerPackageAndAtomic()
    {
        using var host = Host();
        var shopify = await SeedWorldAsync("ms1", "SHOPIFY");
        var n11 = await SeedWorldAsync("ms2", "N11");
        var trendyol = await SeedWorldAsync("ms3", "TRENDYOL");
        var cancelled = await SeedWorldAsync("ms4", "PAZARAMA", derivedStatus: "CANCELLED");
        var other = await SeedWorldAsync("ms5", "SHOPIFY", tenantId: await OtherTenantIdAsync());
        var (operations, csrf) = await SignInAsync(host, fixture, MembershipRole.Operations);
        var (readOnly, readOnlyCsrf) = await SignInAsync(host, fixture, MembershipRole.ReadOnly);
        using (operations)
        using (readOnly)
        {
            const string path = "/api/v1/invoice-workspace/manual-status";
            Assert.Equal(HttpStatusCode.Forbidden, (await CallAsync(readOnly, readOnlyCsrf, HttpMethod.Put, path, new { packageIds = new[] { shopify.Package.Id }, status = "UPLOADED" })).Status);
            Assert.Equal(HttpStatusCode.BadRequest, (await CallAsync(operations, csrf, HttpMethod.Put, path, new { packageIds = new[] { shopify.Package.Id }, status = "UPLOADED" }, withKey: false)).Status);
            var invalidStatus = await CallAsync(operations, csrf, HttpMethod.Put, path, new { packageIds = new[] { shopify.Package.Id }, status = "DONE" });
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "INVOICE_WORKSPACE_STATUS_INVALID"), (invalidStatus.Status, invalidStatus.Code));
            Assert.Equal("INVOICE_WORKSPACE_PACKAGES_INVALID", (await CallAsync(operations, csrf, HttpMethod.Put, path, new { packageIds = Array.Empty<Guid>(), status = "UPLOADED" })).Code);
            Assert.Equal("INVOICE_WORKSPACE_PACKAGES_DUPLICATED", (await CallAsync(operations, csrf, HttpMethod.Put, path, new { packageIds = new[] { shopify.Package.Id, shopify.Package.Id }, status = "UPLOADED" })).Code);
            var foreign = await CallAsync(operations, csrf, HttpMethod.Put, path, new { packageIds = new[] { shopify.Package.Id, other.Package.Id }, status = "UPLOADED" });
            Assert.Equal((HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND"), (foreign.Status, foreign.Code));
            var unsupported = await CallAsync(operations, csrf, HttpMethod.Put, path, new { packageIds = new[] { shopify.Package.Id, trendyol.Package.Id }, status = "UPLOADED" });
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "MANUAL_INVOICE_STATUS_PLATFORM_UNSUPPORTED"), (unsupported.Status, unsupported.Code));
            Assert.Contains("Hiçbir sipariş güncellenmedi.", unsupported.Json.GetProperty("title").GetString(), StringComparison.Ordinal);
            // A package of a fully cancelled order refuses the whole request.
            var refused = await CallAsync(operations, csrf, HttpMethod.Put, path, new { packageIds = new[] { shopify.Package.Id, cancelled.Package.Id }, status = "UPLOADED" });
            Assert.Equal((HttpStatusCode.Conflict, "ORDER_CANCELLED_INVOICE_LOCKED"), (refused.Status, refused.Code));
            Assert.Contains("1 seçili sipariş iptal edildi; iptal edilen siparişin fatura durumu elle değiştirilmez. Hiçbir sipariş güncellenmedi.", refused.Json.GetProperty("title").GetString(), StringComparison.Ordinal);
            Assert.Null(await WithDbAsync(async db => (await db.ShipmentPackages.AsNoTracking().SingleAsync(x => x.Id == shopify.Package.Id)).ManualInvoiceStatus));
            Assert.Empty(await AuditAsync(fixture.TenantId, "INVOICE_WORKSPACE_STATUS_MANUAL", shopify.Package.Id, n11.Package.Id, trendyol.Package.Id, cancelled.Package.Id, other.Package.Id));

            var uploaded = await CallAsync(operations, csrf, HttpMethod.Put, path, new { packageIds = new[] { shopify.Package.Id, n11.Package.Id }, status = " uploaded " });
            Assert.Equal(HttpStatusCode.OK, uploaded.Status);
            Assert.Equal("{\"status\":\"UPLOADED\",\"updatedCount\":2,\"reopenedCount\":0}", uploaded.Text);
            foreach (var world in new[] { shopify, n11 })
            {
                var row = await WithDbAsync(db => db.ShipmentPackages.AsNoTracking().SingleAsync(x => x.Id == world.Package.Id));
                Assert.Equal(("UPLOADED", 2L), (row.ManualInvoiceStatus, row.Version));
                var line = Assert.Single(await AuditAsync(fixture.TenantId, "INVOICE_WORKSPACE_STATUS_MANUAL"), x => x.TargetId == world.Package.Id.ToString("D"));
                Assert.Equal(("ShipmentPackage", "UPLOADED"), (line.TargetType, line.Reason));
            }
            Assert.Equal(1L, (await WithDbAsync(db => db.ShipmentPackages.AsNoTracking().SingleAsync(x => x.Id == trendyol.Package.Id))).Version);

            var pending = await CallAsync(operations, csrf, HttpMethod.Put, path, new { packageIds = new[] { n11.Package.Id }, status = "PENDING" });
            Assert.Equal("{\"status\":\"PENDING\",\"updatedCount\":1,\"reopenedCount\":0}", pending.Text);
            Assert.Equal(("PENDING", 3L), await WithDbAsync(async db => { var row = await db.ShipmentPackages.AsNoTracking().SingleAsync(x => x.Id == n11.Package.Id); return (row.ManualInvoiceStatus!, row.Version); }));
            Assert.Equal(1L, (await WithDbAsync(db => db.ShipmentPackages.AsNoTracking().SingleAsync(x => x.Id == other.Package.Id))).Version);
        }
    }

    // ---- Shopify's own hand-set invoice status

    [PostgreSqlFact]
    public async Task ShopifyInvoiceStatus_ChecksTheInvoiceItsProviderAndItsPackageBeforeWriting()
    {
        using var host = Host();
        var shopify = await SeedWorldAsync("sh1", "SHOPIFY", invoiceStatus: InvoiceStatus.Accepted, providerIsMarket: true);
        var trendyol = await SeedWorldAsync("sh2", "TRENDYOL", invoiceStatus: InvoiceStatus.Accepted);
        var noPackage = await SeedWorldAsync("sh3", "SHOPIFY", invoiceStatus: InvoiceStatus.Accepted, providerIsMarket: true);
        var otherConnection = await SeedWorldAsync("sh4", "SHOPIFY", invoiceStatus: InvoiceStatus.Accepted, providerIsMarket: true);
        var cancelled = await SeedWorldAsync("sh5", "SHOPIFY", derivedStatus: "CANCELLED", invoiceStatus: InvoiceStatus.Accepted, providerIsMarket: true);
        var other = await SeedWorldAsync("sh6", "SHOPIFY", tenantId: await OtherTenantIdAsync(), invoiceStatus: InvoiceStatus.Accepted, providerIsMarket: true);
        await WithDbAsync(async db =>
        {
            await db.Invoices.Where(x => x.Id == noPackage.Invoice!.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.PackageId, (Guid?)null));
            var stray = Connection(fixture.TenantId, "SHOPIFY");
            db.PlatformConnections.Add(stray);
            await db.SaveChangesAsync();
            await db.Orders.Where(x => x.Id == otherConnection.Order.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.ConnectionId, stray.Id));
        });
        var (operations, csrf) = await SignInAsync(host, fixture, MembershipRole.Operations);
        var (readOnly, readOnlyCsrf) = await SignInAsync(host, fixture, MembershipRole.ReadOnly);
        using (operations)
        using (readOnly)
        {
            string Path(World world) => $"/api/v1/invoices/{world.Invoice!.Id:D}/shopify-status";
            Assert.Equal(HttpStatusCode.Forbidden, (await CallAsync(readOnly, readOnlyCsrf, HttpMethod.Put, Path(shopify), new { status = "UPLOADED" })).Status);
            Assert.Equal(HttpStatusCode.BadRequest, (await CallAsync(operations, csrf, HttpMethod.Put, Path(shopify), new { status = "UPLOADED" }, withKey: false)).Status);
            var invalid = await CallAsync(operations, csrf, HttpMethod.Put, Path(shopify), new { status = "DONE" });
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "SHOPIFY_INVOICE_STATUS_INVALID"), (invalid.Status, invalid.Code));
            var missing = await CallAsync(operations, csrf, HttpMethod.Put, $"/api/v1/invoices/{Guid.NewGuid():D}/shopify-status", new { status = "UPLOADED" });
            Assert.Equal((HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND"), (missing.Status, missing.Code));
            var foreign = await CallAsync(operations, csrf, HttpMethod.Put, Path(other), new { status = "UPLOADED" });
            Assert.Equal((HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND"), (foreign.Status, foreign.Code));
            var notShopify = await CallAsync(operations, csrf, HttpMethod.Put, Path(trendyol), new { status = "UPLOADED" });
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "SHOPIFY_INVOICE_ONLY"), (notShopify.Status, notShopify.Code));
            Assert.Contains("yalnız Shopify faturaları", notShopify.Json.GetProperty("title").GetString(), StringComparison.Ordinal);
            var strayOrder = await CallAsync(operations, csrf, HttpMethod.Put, Path(otherConnection), new { status = "UPLOADED" });
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "SHOPIFY_INVOICE_ONLY"), (strayOrder.Status, strayOrder.Code));
            Assert.Contains("aynı Shopify bağlantısına ait bir siparişle", strayOrder.Json.GetProperty("title").GetString(), StringComparison.Ordinal);
            var unpackaged = await CallAsync(operations, csrf, HttpMethod.Put, Path(noPackage), new { status = "UPLOADED" });
            Assert.Equal((HttpStatusCode.UnprocessableEntity, "SHOPIFY_INVOICE_PACKAGE_REQUIRED"), (unpackaged.Status, unpackaged.Code));
            var cancelledReply = await CallAsync(operations, csrf, HttpMethod.Put, Path(cancelled), new { status = "UPLOADED" });
            Assert.Equal((HttpStatusCode.Conflict, "ORDER_CANCELLED_INVOICE_LOCKED"), (cancelledReply.Status, cancelledReply.Code));
            Assert.Empty(await AuditAsync(fixture.TenantId, "SHOPIFY_INVOICE_STATUS_MANUAL", shopify.Package.Id, trendyol.Package.Id, noPackage.Package.Id, otherConnection.Package.Id, cancelled.Package.Id, other.Package.Id));

            var uploaded = await CallAsync(operations, csrf, HttpMethod.Put, Path(shopify), new { status = "uploaded" });
            Assert.Equal(HttpStatusCode.OK, uploaded.Status);
            Assert.Equal($"{{\"id\":\"{shopify.Package.Id}\",\"status\":\"FATURA_KONTROLDE\",\"version\":2}}", uploaded.Text);
            var pending = await CallAsync(operations, csrf, HttpMethod.Put, Path(shopify), new { status = "PENDING" });
            Assert.Equal($"{{\"id\":\"{shopify.Package.Id}\",\"status\":\"FATURA_BEKLIYOR\",\"version\":3}}", pending.Text);
            var package = await WithDbAsync(db => db.ShipmentPackages.AsNoTracking().SingleAsync(x => x.Id == shopify.Package.Id));
            Assert.Equal(("PENDING", 3L), (package.ManualInvoiceStatus, package.Version));
            Assert.Equal(InvoiceStatus.Accepted, (await WithDbAsync(db => db.Invoices.AsNoTracking().SingleAsync(x => x.Id == shopify.Invoice!.Id))).Status);
            var audit = await AuditAsync(fixture.TenantId, "SHOPIFY_INVOICE_STATUS_MANUAL", shopify.Package.Id);
            Assert.Equal(["UPLOADED", "PENDING"], audit.Select(x => x.Reason));
            Assert.All(audit, x => Assert.Equal(("ShipmentPackage", shopify.Package.Id.ToString("D")), (x.TargetType, x.TargetId)));
        }
    }
}
