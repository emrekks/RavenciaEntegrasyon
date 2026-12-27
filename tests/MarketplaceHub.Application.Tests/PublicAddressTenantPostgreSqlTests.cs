using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The public addresses name their tenant themselves (an invoice link's token, a picture's id, a webhook route): whoever opens one gets the
// answer of that tenant, also a person whose session is of another workspace, and never a row of the session's own. Two hosts: the session's
// one, and one where a query without a tenant is refused (ARC-011 F5) for the caller without a session. The provider documents' links:
// PublicInvoiceLinkApiTests.
[Collection("postgres-integration")]
public sealed class PublicAddressTenantPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private const string PublicBaseUrl = "https://hub.ravencia-test.com/";
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];
    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.4\n% B\n%%EOF\n");

    private sealed record World(Guid Tenant, PlatformConnection Store, string RouteToken, string ClosedToken, string Shop, Guid Picture, Guid Draft, string ManualLink);

    // Seeded with the answering host's own services: each host has its own key for the route tokens.
    private static async Task<World> SeedAsync(IServiceProvider services)
    {
        var tenant = Guid.CreateVersion7();
        await using var scope = services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(tenant);
        var (db, files) = (scope.ServiceProvider.GetRequiredService<AppDbContext>(), scope.ServiceProvider.GetRequiredService<IPrivateFileStorage>());
        var protection = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>();
        var hasher = scope.ServiceProvider.GetRequiredService<TokenHasher>();
        var now = DateTimeOffset.UtcNow;
        var run = Guid.NewGuid().ToString("N")[..12];
        db.Tenants.Add(new Tenant { Id = tenant, Code = $"public-{run}", DisplayName = "Public", CreatedAt = now, UpdatedAt = now });
        var store = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant, PublicId = Guid.CreateVersion7(), PlatformCode = "SHOPIFY", Environment = "PRODUCTION", DisplayName = "B mağazası", ExternalStoreId = $"shop-{run}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
        db.PlatformConnections.Add(store);
        var (route, closed) = ($"open-{run}", $"closed-{run}");
        var secret = BoundSecret.ProtectForConnection(protection.CreateProtector("MarketplaceHub.WebhookVerifier.v1"), tenant, store.Id, "{}");
        db.WebhookSubscriptions.AddRange(
            new WebhookSubscription { Id = Guid.CreateVersion7(), TenantId = tenant, ConnectionId = store.Id, RouteTokenHash = hasher.Hash(route), AuthenticationType = "ROUTE_TOKEN", ProtectedVerifierSecret = secret, Status = "ACTIVE" },
            new WebhookSubscription { Id = Guid.CreateVersion7(), TenantId = tenant, ConnectionId = store.Id, RouteTokenHash = hasher.Hash(closed), AuthenticationType = "ROUTE_TOKEN", ProtectedVerifierSecret = secret, Status = "DISABLED" });

        async Task<FileAsset> FileAsync(byte[] bytes, string name, string mime, string classification)
        {
            await using var content = new MemoryStream(bytes, writable: false);
            var asset = new FileAsset { Id = Guid.CreateVersion7(), TenantId = tenant, Classification = classification, RelativePath = await files.SaveAsync(tenant, $"{Guid.NewGuid():N}-{name}", mime, content, bytes.LongLength, CancellationToken.None), OriginalNameSafe = name, MimeType = mime, SizeBytes = bytes.LongLength, Sha256 = Convert.ToHexString(SHA256.HashData(Guid.NewGuid().ToByteArray())), Status = "ACTIVE", CreatedAt = now };
            db.FileAssets.Add(asset);
            return asset;
        }
        async Task<Guid> PictureAsync(bool live)
        {
            var card = new Product { Id = Guid.CreateVersion7(), TenantId = tenant, Title = "B ürünü", Description = "", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
            var file = await FileAsync(Png, "foto.png", "image/png", "PRODUCT_MEDIA");
            db.Products.Add(card);
            db.ProductMedia.Add(new ProductMedia { Id = Guid.CreateVersion7(), TenantId = tenant, ProductId = card.Id, FileAssetId = file.Id, MediaRole = "GALLERY", SortOrder = 1, Status = "ACTIVE" });
            if (live) db.ChannelListingProfiles.Add(new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenant, ConnectionId = store.Id, ProductId = card.Id, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "LIVE" });
            return file.Id;
        }
        var (picture, draft) = (await PictureAsync(live: true), await PictureAsync(live: false));

        var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant, ConnectionId = store.Id, ExternalOrderId = run, OrderNumber = run, Currency = "TRY", GrossAmount = 120m, NetAmount = 120m, OrderedAt = now, LastRemoteModifiedAt = now, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "DELIVERED", CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived();
        var invoice = await FileAsync(Pdf, "fatura.pdf", "application/pdf", "INVOICE_DOCUMENT_MANUAL");
        var document = Guid.CreateVersion7();
        var link = ManualOrderInvoiceDocumentLink.Create(protection, PublicBaseUrl, tenant, document);
        db.Orders.Add(order);
        db.ManualOrderInvoiceDocuments.Add(new ManualOrderInvoiceDocument { Id = document, TenantId = tenant, OrderId = order.Id, ConnectionId = store.Id, IdempotencyKey = $"public-{run}", DocumentType = "PDF", DocumentUrl = link, FileAssetId = invoice.Id, Sha256 = invoice.Sha256, Status = "ACTIVE", CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        return new World(tenant, store, route, closed, store.ExternalStoreId, picture, draft, link);
    }

    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_public_address_answers_for_its_own_tenant_whoever_opens_it(bool signedIntoAnotherWorkspace)
    {
        using var strict = signedIntoAnotherWorkspace ? null : fixture.Host!.WithWebHostBuilder(builder => builder.UseSetting(TenantIsolationChecks.ScopeRequiredKey, "enforce"));
        var b = await SeedAsync((strict ?? fixture.Host!).Services);
        using var client = strict?.CreateClient() ?? await SignedInAsync();

        using var picture = await client.GetAsync($"/api/v1/public/product-media/{b.Picture:D}/content");
        Assert.Equal((HttpStatusCode.OK, "image/png"), (picture.StatusCode, picture.Content.Headers.ContentType?.MediaType));
        Assert.Equal(Png, await picture.Content.ReadAsByteArrayAsync());
        foreach (var hidden in new[] { b.Draft, Guid.NewGuid() })
        {
            using var refused = await client.GetAsync($"/api/v1/public/product-media/{hidden:D}/content");
            Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        }

        using var invoice = await client.GetAsync(new Uri(b.ManualLink).PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, invoice.StatusCode);
        Assert.Equal(Pdf, await invoice.Content.ReadAsByteArrayAsync());

        // A delivery is taken for the address's store; a call to its closed definition is refused and kept on it; an unknown address is not.
        Assert.Equal(HttpStatusCode.OK, await DeliverAsync(client, b, b.RouteToken));
        Assert.Equal(HttpStatusCode.NotFound, await DeliverAsync(client, b, b.ClosedToken));
        Assert.Equal(HttpStatusCode.NotFound, await DeliverAsync(client, b with { Store = new PlatformConnection { PublicId = Guid.NewGuid(), PlatformCode = "SHOPIFY", Environment = "PRODUCTION", DisplayName = "-", ExternalStoreId = "-", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" } }, b.RouteToken));
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(b.Store.Id, (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == b.Tenant)).ConnectionId);
        Assert.Equal(1, await db.InboxMessages.CountAsync(x => x.TenantId == b.Tenant));
        Assert.Equal(MarketplaceWebhookService.CallsRejectedCode, (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == b.Tenant)).Code);
        Assert.Equal(0, await db.IntegrationJobs.CountAsync(x => x.TenantId == fixture.TenantId));
        Assert.Equal(0, await db.OperationalIssues.CountAsync(x => x.TenantId == fixture.TenantId));
    }

    // Signed into the fixture's workspace, which B's rows are not of: the picture is not in its own (signed-in) address.
    private async Task<HttpClient> SignedInAsync()
    {
        var (client, _, signIn) = await fixture.SignInAsync(MembershipRole.Owner, ownNetwork: true);
        using (signIn) Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        using var me = await client.GetAsync("/api/v1/auth/me");
        Assert.Equal(fixture.TenantId, (await me.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("tenantId").GetGuid());
        return client;
    }

    private static async Task<HttpStatusCode> DeliverAsync(HttpClient client, World b, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/hooks/{b.Store.PublicId:D}/{token}") { Content = new StringContent("{\"id\":1}", Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Shopify-Topic", "orders/updated");
        request.Headers.Add("X-Shopify-Shop-Domain", $"{b.Shop}.myshopify.com");
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }
}
