using System.Net;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// What leaves the panel at the edges of the price and write rules: an offer kept without VAT, a rounding mode that rounds up,
// and an e-invoice cancellation with a write switch off. Needs the real schema.
[Collection("postgres-integration")]
public sealed class StockPriceOutboundEdgesPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>, IAsyncLifetime
{
    private readonly Tenant tenant = new()
    {
        Id = Guid.CreateVersion7(),
        Code = $"outbound-edges-{Guid.NewGuid():N}",
        DisplayName = "outbound-edges",
        Status = RecordStatus.Active,
        Timezone = "Europe/Istanbul",
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Version = 1
    };

    public Task InitializeAsync() => Task.CompletedTask;

    // The queued sends stay PENDING; the lease tests in the same database take any pending job.
    public async Task DisposeAsync()
    {
        await using var db = fixture.CreateContext();
        await db.IntegrationJobs.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
    }

    // A price kept without VAT goes to the price/stock send with the VAT added at the model's rate (never the one
    // left on the offer, 20 here), and the rounding mode
    // that rounds up takes the next kuruş where the panel's usual one does not, at %1 and at %10 alike.
    [PostgreSqlTheory]
    [InlineData(1, "HALF_EVEN", 100.99, 151.49)]
    [InlineData(1, "UP", 101.00, 151.50)]
    [InlineData(1, "CEILING", 101.00, 151.50)]
    [InlineData(10, "HALF_EVEN", 109.99, 164.99)]
    [InlineData(10, "UP", 110.00, 165.00)]
    [InlineData(10, "CEILING", 110.00, 165.00)]
    public async Task APriceKeptWithoutVat_IsSentWithItsVat_RoundedByTheOffersMode(int vatRate, string roundingMode, double sale, double list)
    {
        var trendyol = NewConnection("TRENDYOL");
        var (product, variant) = NewVariant("EDGE-1", "8690000000219", null, vatRate, "EXCLUDED");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(trendyol);
            seed.Products.Add(product);
            seed.ProductVariants.Add(variant);
            seed.InventoryItems.Add(NewInventory(variant));
            seed.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = trendyol.Id, VariantId = variant.Id, SalePrice = 99.991m, ListPrice = 149.991m, Currency = "TRY", VatRate = 20m, VatInclusion = "EXCLUDED", RoundingMode = roundingMode, Status = "ACTIVE", PriceVersion = 1, Version = 1 });
            seed.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = trendyol.Id, VariantId = variant.Id, ExternalId = "778001", ExternalBarcode = "8690000000219" });
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var draft = await new PriceInventoryComposer(db).BuildAsync(tenant.Id, trendyol.Id, new(), CancellationToken.None);

        Assert.True(draft.Succeeded, draft.Error?.Message);
        var line = Assert.Single(draft.Value!.Lines);
        Assert.Equal(((decimal)sale, (decimal)list), (line.SalePrice, line.ListPrice));

        // A model without a rate leaves the price unknown: the stock goes alone and the line says why.
        await db.ProductModels.Where(x => x.TenantId == tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.VatRate, (decimal?)null));
        var stockOnly = await new PriceInventoryComposer(db).BuildAsync(tenant.Id, trendyol.Id, new(), CancellationToken.None);
        Assert.True(stockOnly.Succeeded, stockOnly.Error?.Message);
        var unpriced = Assert.Single(stockOnly.Value!.Lines);
        Assert.Equal((true, false, PanelPriceOfferPolicy.PriceVatUnknownNote), (unpriced.PriceOmitted, unpriced.QuantityOmitted, unpriced.PriceNote));
        Assert.DoesNotContain("salePrice", stockOnly.Value.PayloadJson, StringComparison.Ordinal);
    }

    // A bulk publication of a card priced without VAT: the queued request carries the price with VAT, not the panel's bare one.
    [PostgreSqlFact]
    public async Task BulkPublication_OfACardPricedWithoutVat_QueuesThePriceWithVat()
    {
        var now = DateTimeOffset.UtcNow;
        var pttAvm = NewConnection("PTTAVM");
        var category = new Category { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = "Bluz", NormalizedName = "BLUZ", Path = "Bluz", IsLeaf = true, IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 };
        var snapshot = new ReferenceSnapshot { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, ResourceType = "CATEGORIES", ScopeExternalId = "", SourceVersion = "categories-v1", ContentHash = "hash-categories-v1", FetchedAt = now, IsCurrent = true, ItemCount = 1 };
        var (product, variant) = NewVariant("EDGE-2", "8690000000226", category.Id, 10m, "EXCLUDED");
        product.DefaultSalePrice = 499m;
        product.DefaultListPrice = 599m;
        var asset = new FileAsset { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Classification = "PRODUCT_MEDIA_URL", RelativePath = "https://cdn.example.com/edge.jpg", MimeType = "image/jpeg", Sha256 = Guid.NewGuid().ToString("N"), Status = "ACTIVE", CreatedAt = now };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(pttAvm);
            seed.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, ResourceType = MarketplaceExternalWritePolicies.Manual, IntervalSeconds = 0, Enabled = true, Version = 1 });
            seed.Categories.Add(category);
            seed.ReferenceSnapshots.Add(snapshot);
            seed.ReferenceItems.Add(new ReferenceItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, SnapshotId = snapshot.Id, ResourceType = "CATEGORIES", ExternalId = "1632", Name = "Bluz", NormalizedName = "BLUZ", Path = "Bluz", PayloadHash = "h", IsActive = true, IsLeaf = true });
            seed.CategoryMappings.Add(new CategoryMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, SnapshotId = snapshot.Id, LocalId = category.Id, ExternalId = "1632", Status = "VERIFIED", VerifiedAt = now, Version = 1 });
            seed.Products.Add(product);
            seed.ProductVariants.Add(variant);
            seed.FileAssets.Add(asset);
            seed.ProductMedia.Add(new ProductMedia { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, FileAssetId = asset.Id, MediaRole = "GALLERY", SortOrder = 0, Status = "ACTIVE" });
            seed.InventoryItems.Add(NewInventory(variant));
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var writesOn = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build();
        var result = await CatalogServiceGraph.Create(db, null!, writesOn, fixture.TimeProvider, cache)
            .EnqueueBulkPublicationAsync(tenant.Id, Guid.CreateVersion7(), new BulkPublicationCommand([product.Id], [pttAvm.Id]), $"bulk-{Guid.NewGuid():N}", "trace", CancellationToken.None);

        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Empty(result.Value!.Failed);
        var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.JobType == MarketplaceJobTypes.ProductCreate);
        var sent = PttAvmProductPayloadRules.Read(PttAvmFamilySend.Read(job.PayloadJson)?.PayloadJson ?? job.PayloadJson, out var problem);
        Assert.True(sent is not null, problem);
        Assert.Equal((548.90m, 10m), (sent.PriceWithVat, sent.VatRate));
    }

    // A cancellation reaches the provider only with both write switches on (the server's flag and the connection's own), as a
    // submission does: then it signs in and asks for that invoice of that company to be cancelled. The handler answers every
    // request itself; nothing leaves the computer.
    [PostgreSqlTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AnInvoiceCancellation_ReachesTheProviderOnlyWithBothWriteSwitchesOn(bool global, bool connectionSwitch)
    {
        var now = DateTimeOffset.UtcNow;
        var protection = new EphemeralDataProtectionProvider();
        var eFaturam = NewConnection("TRENDYOL_EFATURAM");
        eFaturam.ApiVersion = "1.0.0";
        eFaturam.SettingsJson = connectionSwitch ? """{"ExternalWritesEnabled":true}""" : """{"ExternalWritesEnabled":false}""";
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(eFaturam);
            seed.PlatformCredentials.Add(new PlatformCredential
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ConnectionId = eFaturam.Id,
                CredentialType = "EMAIL_PASSWORD",
                ProtectedPayload = BoundSecret.ProtectForConnection(protection.CreateProtector(BoundSecret.CredentialPurpose), tenant.Id, eFaturam.Id, JsonSerializer.Serialize(new { Email = "fatura@example.test", Password = "test-only" })),
                MaskedHint = "test",
                CreatedAt = now,
                Version = 1
            });
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        using var handler = new EFaturamHandler();
        var options = Options.Create(new TrendyolEFaturamOptions());
        var clock = new FrozenClock(now);
        var client = new TrendyolEFaturamHttpClient(new Factory(handler), new TrendyolEFaturamAuthenticationHandler(db, protection, options),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = global ? "true" : "false" }).Build(),
            options, null!, clock, NullLogger<TrendyolEFaturamHttpClient>.Instance, new TrendyolEFaturamTokenCache(clock), new TrendyolEFaturamTaxpayerCache(clock));

        var ettn = Guid.NewGuid().ToString();
        var cancelled = await client.CancelAsync(new AdapterContext(tenant.Id, eFaturam.Id, "cancel-switches", "cancel-switches", now.AddMinutes(1)),
            new InvoiceCancellation("ref-1", ettn, "test"), CancellationToken.None);

        if (!global || !connectionSwitch)
        {
            Assert.Empty(handler.Requests);
            Assert.Equal("CAPABILITY_NOT_VERIFIED", cancelled.Error!.Code);
            return;
        }
        Assert.True(cancelled.IsSuccess, cancelled.Error?.SafeMessage);
        Assert.Equal(("ref-1", "CANCELLATION_SUBMITTED"), (cancelled.Value!.ExternalReference, cancelled.Value.RawStatus));
        Assert.Equal(["POST /api/auth/signin", "POST /api/invoice/documents/earchive/cancel"], handler.Requests.Select(x => x.Line));
        var (_, authorization, body) = handler.Requests[1];
        Assert.Equal($"Bearer {EFaturamHandler.Token}", authorization);
        using var sent = JsonDocument.Parse(body);
        Assert.Equal(["companyId", "invoiceUuid"], sent.RootElement.EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal));
        Assert.Equal((ettn, 41L), (sent.RootElement.GetProperty("invoiceUuid").GetString(), sent.RootElement.GetProperty("companyId").GetInt64()));
    }

    // Signs in as user 7 of company 41 and accepts what follows.
    private sealed class EFaturamHandler : HttpMessageHandler
    {
        public static readonly string Token = $"{Segment("""{"alg":"none"}""")}.{Segment("""{"companyId":41,"userId":7}""")}.signature";

        public List<(string Line, string? Authorization, string Body)> Requests { get; } = [];

        private static string Segment(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add(($"{request.Method} {path}", request.Headers.Authorization?.ToString(), request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            if (path == "/api/auth/signin") response.Headers.TryAddWithoutValidation("x-access-token", Token);
            return response;
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private PlatformConnection NewConnection(string platformCode) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platformCode,
        Environment = "PRODUCTION",
        DisplayName = platformCode,
        ExternalStoreId = $"store-{Guid.NewGuid():N}",
        Status = "ACTIVE",
        ApiVersion = "V1",
        SettingsJson = """{"ExternalWritesEnabled":true}"""
    };

    private (Product Product, ProductVariant Variant) NewVariant(string code, string barcode, Guid? categoryId, decimal? vatRate = null, string? vatInclusion = null)
    {
        var now = DateTimeOffset.UtcNow;
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Yonca Bluz", Description = "Penye bluz", CategoryId = categoryId, VatRate = vatRate, VatInclusion = vatInclusion, Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        return (product, new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = $"{code}-S", SkuNormalized = $"{code}-S", Barcode = barcode, BarcodeNormalized = barcode, ModelCode = code, OptionSignature = "Renk: Siyah | Beden: S", Desi = 1m, CreatedAt = now, UpdatedAt = now });
    }

    private InventoryItem NewInventory(ProductVariant variant) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 3m, Available = 3m };
}
