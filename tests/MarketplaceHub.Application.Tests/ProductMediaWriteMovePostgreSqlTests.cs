using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Files;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-004, second move (10 Dec 2026): the product picture writes (upload, link by URL, clear, delete one or many, family
// reorder, Kaydet's reconcile) move from the catalogue endpoints into a service. This class pins every answer (status, code,
// body names and values, headers) and what each call leaves in the tables (picture rows with their order, role and state,
// the card's version, its size chart, the stored file, the file rows) through the real API pipeline on PostgreSQL. It was
// written and run green against the endpoints that still held the context; the move keeps every line.
[Collection("postgres-integration")]
public sealed class ProductMediaWriteMovePostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private readonly Dictionary<Guid, string> labels = [];

    private static HttpRequestMessage Keyed(HttpMethod method, string path, string csrf, object? body = null, long? ifMatch = null)
    {
        var request = ApiTestHost.Json(method, path, csrf, body);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        if (ifMatch is { } version) request.Headers.TryAddWithoutValidation("If-Match", $"\"v{version}\"");
        return request;
    }

    private async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> work)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private Task WithDbAsync(Func<AppDbContext, Task> work) => WithDbAsync(async db => { await work(db); return 0; });

    private static async Task ExpectProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        using (response)
        {
            Assert.Equal(status, response.StatusCode);
            Assert.Equal(code, (await ApiTestHost.ProblemAsync(response)).GetProperty("code").GetString());
        }
    }

    private static string UrlOf(FileAsset asset) => asset.Classification == "PRODUCT_MEDIA_URL" ? asset.RelativePath : $"/api/v1/files/product-media/{asset.Id:D}/content";

    // ---- seeding

    private sealed record Seed(Brand Brand, string ModelCode);

    private async Task<Seed> NewFamilyAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var brand = new Brand { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, Name = $"Marka{Guid.NewGuid():N}"[..12], NormalizedName = $"MARKA{Guid.NewGuid():N}"[..12].ToUpperInvariant(), CreatedAt = now, UpdatedAt = now };
        await WithDbAsync(async db =>
        {
            db.Brands.Add(brand);
            await db.SaveChangesAsync();
        });
        return new(brand, $"MC{Guid.NewGuid():N}"[..12].ToUpperInvariant());
    }

    private async Task<(Product Product, ProductVariant Variant)> NewCardAsync(Seed family, string title)
    {
        var now = DateTimeOffset.UtcNow;
        var card = new Product { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, Title = title, Description = "", BrandId = family.Brand.Id, VatRate = 10m, VatInclusion = "INCLUDED", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var sku = $"SKU-{Guid.NewGuid():N}"[..20].ToUpperInvariant();
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ProductId = card.Id, Sku = sku, SkuNormalized = sku, ModelCode = family.ModelCode, OptionSignature = $"Renk: {title}", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        await WithDbAsync(async db =>
        {
            db.Products.Add(card);
            db.ProductVariants.Add(variant);
            await db.SaveChangesAsync();
        });
        return (card, variant);
    }

    private async Task<FileAsset> NewAssetAsync(string label, string classification = "PRODUCT_MEDIA", string? url = null, string status = "ACTIVE")
    {
        var asset = new FileAsset
        {
            Id = Guid.CreateVersion7(),
            TenantId = fixture.TenantId,
            Classification = classification,
            RelativePath = url ?? $"{fixture.TenantId:N}/{Guid.NewGuid():N}.png",
            OriginalNameSafe = label,
            MimeType = url is null ? "image/png" : "image/remote",
            SizeBytes = 8,
            Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Guid.NewGuid().ToByteArray())),
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow
        };
        labels[asset.Id] = label;
        await WithDbAsync(async db =>
        {
            db.FileAssets.Add(asset);
            await db.SaveChangesAsync();
        });
        return asset;
    }

    private async Task<ProductMedia> NewMediaAsync(Product product, FileAsset asset, int sortOrder, string role, string status = "ACTIVE", Guid? variantId = null)
    {
        var media = new ProductMedia { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ProductId = product.Id, VariantId = variantId, FileAssetId = asset.Id, MediaRole = role, SortOrder = sortOrder, Status = status };
        await WithDbAsync(async db =>
        {
            db.ProductMedia.Add(media);
            await db.SaveChangesAsync();
        });
        return media;
    }

    // One line per picture row of the cards: scope (P: the card's gallery, V: a variant's), order, role, state, which file.
    private async Task<string> SnapAsync(params Product[] products)
    {
        var ids = products.Select(x => x.Id).ToArray();
        var rows = await WithDbAsync(db => db.ProductMedia.AsNoTracking().Where(x => ids.Contains(x.ProductId)).ToListAsync());
        string Label(Guid assetId) => labels.TryGetValue(assetId, out var label) ? label : "new";
        return string.Join(" | ", rows.OrderBy(x => Array.IndexOf(ids, x.ProductId)).ThenBy(x => x.VariantId is null ? 0 : 1).ThenBy(x => x.SortOrder).ThenBy(x => x.Status)
            .Select(x => $"p{Array.IndexOf(ids, x.ProductId) + 1}/{(x.VariantId is null ? "P" : "V")}/{x.SortOrder}/{x.MediaRole}/{x.Status}/{Label(x.FileAssetId)}"));
    }

    private Task<long> VersionAsync(Product product) => WithDbAsync(db => db.Products.AsNoTracking().Where(x => x.Id == product.Id).Select(x => x.Version).SingleAsync());

    private async Task<(HttpClient Client, string Csrf)> AdminAsync()
    {
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Administrator, ownNetwork: true);
        signIn.Dispose();
        return (client, csrf);
    }

    // ---- upload

    private static readonly byte[] PngMagic = [137, 80, 78, 71, 13, 10, 26, 10];

    private static byte[] Png() => [.. PngMagic, .. Guid.NewGuid().ToByteArray()];

    private static HttpRequestMessage Upload(string csrf, Guid productId, byte[]? bytes, string contentType = "image/png", Guid? variantId = null, string? sortOrder = null, string? mediaRole = null, string? altText = null, bool form = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/files/product-media") { Headers = { { "X-CSRF-TOKEN", csrf } } };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        if (!form)
        {
            request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
            return request;
        }
        var content = new MultipartFormDataContent();
        if (bytes is not null)
        {
            var file = new ByteArrayContent(bytes);
            file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
            content.Add(file, "file", "foto.png");
        }
        if (productId != Guid.Empty) content.Add(new StringContent(productId.ToString("D")), "productId");
        if (variantId is { } variant) content.Add(new StringContent(variant.ToString("D")), "variantId");
        if (sortOrder is not null) content.Add(new StringContent(sortOrder), "sortOrder");
        if (mediaRole is not null) content.Add(new StringContent(mediaRole), "mediaRole");
        if (altText is not null) content.Add(new StringContent(altText), "altText");
        request.Content = content;
        return request;
    }

    [PostgreSqlFact]
    public async Task Upload_RefusesAsBeforeAndStoresTheFileThenTheRowsInOrder()
    {
        var family = await NewFamilyAsync();
        var (card, variant) = await NewCardAsync(family, "Yükleme");
        var (client, csrf) = await AdminAsync();
        using (client)
        {
            await ExpectProblemAsync(await client.SendAsync(Upload(csrf, card.Id, null, form: false)), HttpStatusCode.UnprocessableEntity, "VALIDATION_FAILED");
            await ExpectProblemAsync(await client.SendAsync(Upload(csrf, Guid.Empty, Png())), HttpStatusCode.UnprocessableEntity, "VALIDATION_FAILED");
            await ExpectProblemAsync(await client.SendAsync(Upload(csrf, card.Id, null)), HttpStatusCode.UnprocessableEntity, "VALIDATION_FAILED");
            await ExpectProblemAsync(await client.SendAsync(Upload(csrf, Guid.NewGuid(), Png())), HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND");
            await ExpectProblemAsync(await client.SendAsync(Upload(csrf, card.Id, Png(), variantId: Guid.NewGuid())), HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND");
            await ExpectProblemAsync(await client.SendAsync(Upload(csrf, card.Id, Png(), "text/plain")), HttpStatusCode.UnprocessableEntity, "VALIDATION_FAILED");
            await ExpectProblemAsync(await client.SendAsync(Upload(csrf, card.Id, Png(), "image/jpeg")), HttpStatusCode.UnprocessableEntity, "VALIDATION_FAILED");
            await ExpectProblemAsync(await client.SendAsync(Upload(csrf, card.Id, Png(), sortOrder: "abc")), HttpStatusCode.UnprocessableEntity, "PRODUCT_MEDIA_SORT_INVALID");
            await ExpectProblemAsync(await client.SendAsync(Upload(csrf, card.Id, Png(), sortOrder: "1000")), HttpStatusCode.UnprocessableEntity, "PRODUCT_MEDIA_SORT_INVALID");
            Assert.Equal("", await SnapAsync(card));
            Assert.Equal(1, await VersionAsync(card));

            var first = Png();
            using var created = await client.SendAsync(Upload(csrf, card.Id, first, sortOrder: "0", altText: "  Ön yüz  "));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            Assert.Equal($"/api/v1/products/{card.Id:D}", created.Headers.Location?.ToString());
            var body = await created.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(["id", "productId", "variantId", "fileAssetId", "mediaRole", "sortOrder", "altText", "status"], body.EnumerateObject().Select(x => x.Name).ToArray());
            Assert.Equal((card.Id, JsonValueKind.Null, "GALLERY", 0, "Ön yüz", "ACTIVE"),
                (body.GetProperty("productId").GetGuid(), body.GetProperty("variantId").ValueKind, body.GetProperty("mediaRole").GetString(), body.GetProperty("sortOrder").GetInt32(), body.GetProperty("altText").GetString(), body.GetProperty("status").GetString()));
            var firstAssetId = body.GetProperty("fileAssetId").GetGuid();
            labels[firstAssetId] = "first";
            var asset = await WithDbAsync(db => db.FileAssets.AsNoTracking().SingleAsync(x => x.Id == firstAssetId));
            Assert.Equal((fixture.TenantId, "PRODUCT_MEDIA", "image/png", (long)first.Length, "ACTIVE", "foto.png", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(first))),
                (asset.TenantId, asset.Classification, asset.MimeType, asset.SizeBytes, asset.Status, asset.OriginalNameSafe, asset.Sha256));
            var root = fixture.Host!.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["Storage:Root"]!;
            Assert.Equal(first, await File.ReadAllBytesAsync(Path.Combine(root, asset.RelativePath)));
            Assert.Equal("p1/P/0/GALLERY/ACTIVE/first", await SnapAsync(card));
            Assert.Equal(2, await VersionAsync(card));

            // The same bytes again for the same place: the same file row, the same picture row.
            using var again = await client.SendAsync(Upload(csrf, card.Id, first, sortOrder: "0"));
            Assert.Equal(HttpStatusCode.Created, again.StatusCode);
            Assert.Equal(firstAssetId, (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("fileAssetId").GetGuid());
            Assert.Equal(1, await WithDbAsync(db => db.FileAssets.AsNoTracking().CountAsync(x => x.TenantId == fixture.TenantId && x.Sha256 == asset.Sha256)));
            Assert.Equal("p1/P/0/GALLERY/ACTIVE/first", await SnapAsync(card));

            // Another picture for a place a live one holds goes after the gallery, with the plain role.
            using var second = await client.SendAsync(Upload(csrf, card.Id, Png(), sortOrder: "0", mediaRole: "primary"));
            var secondBody = await second.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal((HttpStatusCode.Created, 1, "GALLERY"), (second.StatusCode, secondBody.GetProperty("sortOrder").GetInt32(), secondBody.GetProperty("mediaRole").GetString()));
            // A free place keeps the asked role (upper-cased).
            using var third = await client.SendAsync(Upload(csrf, card.Id, Png(), sortOrder: "5", mediaRole: "detail", variantId: variant.Id));
            var thirdBody = await third.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal((HttpStatusCode.Created, 5, "DETAIL", variant.Id), (third.StatusCode, thirdBody.GetProperty("sortOrder").GetInt32(), thirdBody.GetProperty("mediaRole").GetString(), thirdBody.GetProperty("variantId").GetGuid()));

            // A gallery the user has ordered keeps its ordered roles.
            await WithDbAsync(db => db.ProductMedia.Where(x => x.ProductId == card.Id && x.VariantId == null && x.SortOrder == 0).ExecuteUpdateAsync(set => set.SetProperty(x => x.MediaRole, "ORDERED_PRIMARY")));
            using var ordered = await client.SendAsync(Upload(csrf, card.Id, Png(), sortOrder: "0"));
            var orderedBody = await ordered.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal((2, "ORDERED_GALLERY"), (orderedBody.GetProperty("sortOrder").GetInt32(), orderedBody.GetProperty("mediaRole").GetString()));
            Assert.Equal(6, await VersionAsync(card));
        }
        await AssertStoredFileThenRowsAsync((await NewCardAsync(family, "Yazma sırası")).Product);
    }

    // A picture over the pixel limit is refused with the limit and what to do; neither a file nor a row is left behind.
    [PostgreSqlFact]
    public async Task Upload_RefusesAPictureOverThePixelLimitBeforeStoringIt()
    {
        var (card, _) = await NewCardAsync(await NewFamilyAsync(), "Büyük görsel");
        var (client, csrf) = await AdminAsync();
        using (client)
        {
            var large = ProductMediaRenditionTests.PngHeader(10000, 6000);
            using var response = await client.SendAsync(Upload(csrf, card.Id, large, sortOrder: "0"));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            var problem = await ApiTestHost.ProblemAsync(response);
            Assert.Equal("PRODUCT_MEDIA_TOO_MANY_PIXELS", problem.GetProperty("code").GetString());
            var title = problem.GetProperty("title").GetString()!;
            Assert.Contains("10000x6000", title, StringComparison.Ordinal);
            Assert.Contains("50 milyon piksel", title, StringComparison.Ordinal);
            Assert.Contains("küçültüp yeniden yükleyin", title, StringComparison.Ordinal);

            var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(large));
            Assert.Equal(0, await WithDbAsync(db => db.FileAssets.AsNoTracking().CountAsync(x => x.TenantId == fixture.TenantId && x.Sha256 == sha)));
            Assert.Equal("", await SnapAsync(card));
            Assert.Equal(1, await VersionAsync(card));
        }
    }

    // The order of the writes, which the answer and the rows cannot show: the bytes are staged, the file row is saved, only
    // then does the file get its final name, and the picture row comes last. The service is run directly with a storage
    // and a context that note each step.
    private async Task AssertStoredFileThenRowsAsync(Product card)
    {
        var steps = new List<string>();
        var services = fixture.Host!.Services;
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")!).AddInterceptors(new SavedRows(steps)).Options;
        await using var db = TestDb.New(options);
        var service = new ProductMediaWriteService(db, new NotedStorage(services.GetRequiredService<IPrivateFileStorage>(), steps), services.GetRequiredService<ProductMediaRenditions>(), TimeProvider.System);

        await service.AddUploadAsync(fixture.TenantId, card.Id, null, Png(), "image/png", "foto.png", 0, null, null, CancellationToken.None);

        Assert.Equal(["file staged", "saved FileAsset", "file committed", "saved ProductMedia"], steps);
    }

    // Which file and picture rows each successful save added.
    private sealed class SavedRows(List<string> steps) : SaveChangesInterceptor
    {
        private string[] adding = [];

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            adding = [.. eventData.Context!.ChangeTracker.Entries().Where(x => x.State == EntityState.Added && x.Entity is FileAsset or ProductMedia).Select(x => x.Entity.GetType().Name)];
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            steps.AddRange(adding.Select(name => $"saved {name}"));
            adding = [];
            return ValueTask.FromResult(result);
        }
    }

    // The real storage, noting when a file is staged and when it gets its final name.
    private sealed class NotedStorage(IPrivateFileStorage inner, List<string> steps) : IPrivateFileStorage
    {
        public Task<string> SaveAsync(Guid tenantId, string relativeName, string mimeType, Stream content, long maximumBytes, CancellationToken cancellationToken)
        {
            steps.Add("file written under its final name");
            return inner.SaveAsync(tenantId, relativeName, mimeType, content, maximumBytes, cancellationToken);
        }

        public async Task<IStagedPrivateFile> StageAsync(Guid tenantId, string relativeName, string mimeType, Stream content, long maximumBytes, CancellationToken cancellationToken)
        {
            var staged = await inner.StageAsync(tenantId, relativeName, mimeType, content, maximumBytes, cancellationToken);
            steps.Add("file staged");
            return new NotedFile(staged, steps);
        }

        public Task<Stream> OpenReadAsync(Guid tenantId, string storedPath, CancellationToken cancellationToken) => inner.OpenReadAsync(tenantId, storedPath, cancellationToken);

        public Task<bool> DeleteAsync(Guid tenantId, string storedPath, CancellationToken cancellationToken) => inner.DeleteAsync(tenantId, storedPath, cancellationToken);
    }

    private sealed class NotedFile(IStagedPrivateFile inner, List<string> steps) : IStagedPrivateFile
    {
        public string RelativePath => inner.RelativePath;

        public void Commit()
        {
            inner.Commit();
            steps.Add("file committed");
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    // K11: parallel uploads of one image (to different cards) end with one file row and one stored file; a loser's staged file goes.
    [PostgreSqlFact]
    public async Task Upload_ParallelUploadsOfOneImageShareOneFileRowAndOneStoredFile()
    {
        var family = await NewFamilyAsync();
        var cards = new List<Product>();
        for (var index = 0; index < 6; index++) cards.Add((await NewCardAsync(await NewFamilyAsync(), $"Paralel {index}")).Product);
        var bytes = Png();
        var (client, csrf) = await AdminAsync();
        using (client)
        {
            var responses = await Task.WhenAll(cards.Select(card => client.SendAsync(Upload(csrf, card.Id, bytes, sortOrder: "0"))));
            try
            {
                Assert.All(responses, response => Assert.Equal(HttpStatusCode.Created, response.StatusCode));
                var assetIds = new HashSet<Guid>();
                foreach (var response in responses) assetIds.Add((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("fileAssetId").GetGuid());
                Assert.Single(assetIds);
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
                var asset = await WithDbAsync(db => db.FileAssets.AsNoTracking().SingleAsync(x => x.TenantId == fixture.TenantId && x.Classification == "PRODUCT_MEDIA" && x.Sha256 == hash));
                var root = fixture.Host!.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["Storage:Root"]!;
                var directory = Path.Combine(root, fixture.TenantId.ToString("N"));
                var sameBytes = Directory.EnumerateFiles(directory).Where(file => !file.EndsWith(".staged", StringComparison.Ordinal) && File.ReadAllBytes(file).AsSpan().SequenceEqual(bytes)).ToList();
                Assert.Equal([Path.GetFullPath(Path.Combine(root, asset.RelativePath))], sameBytes.Select(Path.GetFullPath).ToList(), StringComparer.OrdinalIgnoreCase);
                Assert.Empty(Directory.EnumerateFiles(directory, "*.staged"));
                Assert.Equal(6, await WithDbAsync(db => db.ProductMedia.AsNoTracking().CountAsync(x => x.FileAssetId == asset.Id && x.Status == "ACTIVE")));
            }
            finally
            {
                foreach (var response in responses) response.Dispose();
            }
        }
    }

    // ---- link by URL

    [PostgreSqlFact]
    public async Task RegisterUrl_RefusesAsBeforeAndLinksTheAddress()
    {
        var family = await NewFamilyAsync();
        var (card, _) = await NewCardAsync(family, "Bağlantı");
        var taken = await NewAssetAsync("taken", url: "https://cdn.example.com/taken.jpg");
        await WithDbAsync(db => db.FileAssets.Where(x => x.Id == taken.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Classification, "PRODUCT_MEDIA")));
        var (client, csrf) = await AdminAsync();
        using (client)
        {
            HttpRequestMessage Register(string url, int sortOrder = 0, Guid? productId = null, Guid? variantId = null, string? role = null, string? alt = null) =>
                Keyed(HttpMethod.Post, "/api/v1/files/product-media-url", csrf, new { productId = productId ?? card.Id, variantId, url, mediaRole = role, sortOrder, altText = alt });

            await ExpectProblemAsync(await client.SendAsync(Register("http://cdn.example.com/a.jpg")), HttpStatusCode.UnprocessableEntity, "PRODUCT_MEDIA_URL_INVALID");
            await ExpectProblemAsync(await client.SendAsync(Register("https://user:pw@cdn.example.com/a.jpg")), HttpStatusCode.UnprocessableEntity, "PRODUCT_MEDIA_URL_INVALID");
            await ExpectProblemAsync(await client.SendAsync(Register("https://localhost/a.jpg")), HttpStatusCode.UnprocessableEntity, "PRODUCT_MEDIA_URL_INVALID");
            await ExpectProblemAsync(await client.SendAsync(Register("https://127.0.0.1/a.jpg")), HttpStatusCode.UnprocessableEntity, "PRODUCT_MEDIA_URL_INVALID");
            await ExpectProblemAsync(await client.SendAsync(Register("https://cdn.example.com/a.jpg", 1000)), HttpStatusCode.UnprocessableEntity, "PRODUCT_MEDIA_SORT_INVALID");
            await ExpectProblemAsync(await client.SendAsync(Register("https://cdn.example.com/a.jpg", productId: Guid.NewGuid())), HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND");
            await ExpectProblemAsync(await client.SendAsync(Register("https://cdn.example.com/a.jpg", variantId: Guid.NewGuid())), HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND");
            await ExpectProblemAsync(await client.SendAsync(Register("https://cdn.example.com/taken.jpg")), HttpStatusCode.Conflict, "PRODUCT_MEDIA_URL_CONFLICT");
            Assert.Equal("", await SnapAsync(card));

            using var created = await client.SendAsync(Register("https://cdn.example.com/yol/a.jpg", 0, role: "front", alt: "  Ön  "));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            Assert.Equal($"/api/v1/products/{card.Id:D}", created.Headers.Location?.ToString());
            var body = await created.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(["id", "productId", "variantId", "fileAssetId", "url", "mediaRole", "sortOrder", "altText", "status"], body.EnumerateObject().Select(x => x.Name).ToArray());
            Assert.Equal(("https://cdn.example.com/yol/a.jpg", "FRONT", 0, "Ön", "ACTIVE"), (body.GetProperty("url").GetString(), body.GetProperty("mediaRole").GetString(), body.GetProperty("sortOrder").GetInt32(), body.GetProperty("altText").GetString(), body.GetProperty("status").GetString()));
            var assetId = body.GetProperty("fileAssetId").GetGuid();
            var asset = await WithDbAsync(db => db.FileAssets.AsNoTracking().SingleAsync(x => x.Id == assetId));
            Assert.Equal(("PRODUCT_MEDIA_URL", "https://cdn.example.com/yol/a.jpg", "image/remote", 0L, "a.jpg", "ACTIVE"), (asset.Classification, asset.RelativePath, asset.MimeType, asset.SizeBytes, asset.OriginalNameSafe, asset.Status));
            Assert.Equal(2, await VersionAsync(card));

            // The same address again: the same file row; an archived one is switched on again.
            await WithDbAsync(db => db.FileAssets.Where(x => x.Id == assetId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, "ARCHIVED").SetProperty(x => x.ArchivedAt, DateTimeOffset.UtcNow)));
            using var again = await client.SendAsync(Register("https://cdn.example.com/yol/a.jpg", 0));
            Assert.Equal(assetId, (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("fileAssetId").GetGuid());
            var revived = await WithDbAsync(db => db.FileAssets.AsNoTracking().SingleAsync(x => x.Id == assetId));
            Assert.Equal(("ACTIVE", (DateTimeOffset?)null), (revived.Status, revived.ArchivedAt));
            Assert.Equal(1, await WithDbAsync(db => db.FileAssets.AsNoTracking().CountAsync(x => x.TenantId == fixture.TenantId && x.RelativePath == "https://cdn.example.com/yol/a.jpg")));

            using var next = await client.SendAsync(Register("https://cdn.example.com/yol/b.jpg", 0));
            var nextBody = await next.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal((1, "GALLERY"), (nextBody.GetProperty("sortOrder").GetInt32(), nextBody.GetProperty("mediaRole").GetString()));
            Assert.Equal(4, await VersionAsync(card));
        }
    }

    // ---- clear and delete

    [PostgreSqlFact]
    public async Task Clear_ArchivesTheCardsGalleryAndDropsASizeChartThatLostItsPicture()
    {
        var family = await NewFamilyAsync();
        var (card, variant) = await NewCardAsync(family, "Temizle");
        var a = await NewAssetAsync("a");
        var b = await NewAssetAsync("b");
        var c = await NewAssetAsync("c");
        await NewMediaAsync(card, a, 0, "ORDERED_PRIMARY");
        await NewMediaAsync(card, b, 1, "ORDERED_GALLERY");
        await NewMediaAsync(card, c, 0, "PRIMARY", variantId: variant.Id);
        var chartId = Guid.CreateVersion7();
        var keptChartId = Guid.CreateVersion7();
        var other = await NewCardAsync(family, "Temizle 2");
        await NewMediaAsync(other.Product, c, 0, "PRIMARY");
        await WithDbAsync(async db =>
        {
            db.ProductSizeCharts.AddRange(
                new ProductSizeChart { Id = chartId, TenantId = fixture.TenantId, ProductId = card.Id, FileAssetId = a.Id, UpdatedAt = DateTimeOffset.UtcNow.AddDays(-1) },
                new ProductSizeChart { Id = keptChartId, TenantId = fixture.TenantId, ProductId = other.Product.Id, FileAssetId = c.Id, UpdatedAt = DateTimeOffset.UtcNow.AddDays(-1) });
            await db.SaveChangesAsync();
        });
        var (client, csrf) = await AdminAsync();
        using (client)
        {
            await ExpectProblemAsync(await client.SendAsync(Keyed(HttpMethod.Delete, $"/api/v1/files/product-media?productId={Guid.NewGuid():D}", csrf)), HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND");
            using var cleared = await client.SendAsync(Keyed(HttpMethod.Delete, $"/api/v1/files/product-media?productId={card.Id:D}", csrf));
            Assert.Equal(HttpStatusCode.NoContent, cleared.StatusCode);
            Assert.Equal("p1/P/0/ORDERED_PRIMARY/ARCHIVED/a | p1/P/1/ORDERED_GALLERY/ARCHIVED/b | p1/V/0/PRIMARY/ACTIVE/c", await SnapAsync(card));
            Assert.Equal(2, await VersionAsync(card));
            var charts = await WithDbAsync(db => db.ProductSizeCharts.AsNoTracking().Where(x => x.Id == chartId || x.Id == keptChartId).ToDictionaryAsync(x => x.Id, x => x.FileAssetId));
            Assert.Null(charts[chartId]);
            Assert.Equal(c.Id, charts[keptChartId]);

            // Nothing left to clear: no change, no new version.
            using var again = await client.SendAsync(Keyed(HttpMethod.Delete, $"/api/v1/files/product-media?productId={card.Id:D}", csrf));
            Assert.Equal(HttpStatusCode.NoContent, again.StatusCode);
            Assert.Equal(2, await VersionAsync(card));
        }
    }

    [PostgreSqlFact]
    public async Task DeleteItems_ArchivesTheNamedRowsAndRefusesAnUnknownId()
    {
        var family = await NewFamilyAsync();
        var (card, _) = await NewCardAsync(family, "Çoklu sil");
        var a = await NewAssetAsync("a");
        var b = await NewAssetAsync("b");
        var c = await NewAssetAsync("c");
        var ma = await NewMediaAsync(card, a, 0, "PRIMARY");
        var mb = await NewMediaAsync(card, b, 1, "GALLERY");
        var mc = await NewMediaAsync(card, c, 2, "GALLERY", "ARCHIVED");
        var chartId = Guid.CreateVersion7();
        await WithDbAsync(async db =>
        {
            db.ProductSizeCharts.Add(new ProductSizeChart { Id = chartId, TenantId = fixture.TenantId, ProductId = card.Id, FileAssetId = b.Id, UpdatedAt = DateTimeOffset.UtcNow.AddDays(-1) });
            await db.SaveChangesAsync();
        });
        var (client, csrf) = await AdminAsync();
        using (client)
        {
            HttpRequestMessage Delete(IEnumerable<Guid>? ids) => Keyed(HttpMethod.Delete, "/api/v1/files/product-media-items", csrf, new { mediaIds = ids });
            await ExpectProblemAsync(await client.SendAsync(Delete(null)), HttpStatusCode.UnprocessableEntity, "PRODUCT_MEDIA_DELETE_LIMIT");
            await ExpectProblemAsync(await client.SendAsync(Delete([])), HttpStatusCode.UnprocessableEntity, "PRODUCT_MEDIA_DELETE_LIMIT");
            await ExpectProblemAsync(await client.SendAsync(Delete(Enumerable.Range(0, 101).Select(_ => Guid.NewGuid()))), HttpStatusCode.UnprocessableEntity, "PRODUCT_MEDIA_DELETE_LIMIT");
            await ExpectProblemAsync(await client.SendAsync(Delete([ma.Id, Guid.NewGuid()])), HttpStatusCode.NotFound, "PRODUCT_MEDIA_NOT_FOUND");

            // Only archived rows named: nothing to do, no version.
            using var nothing = await client.SendAsync(Delete([mc.Id]));
            Assert.Equal("{\"deletedCount\":0}", await nothing.Content.ReadAsStringAsync());
            Assert.Equal(1, await VersionAsync(card));

            using var deleted = await client.SendAsync(Delete([mb.Id, mc.Id, mb.Id]));
            Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
            Assert.Equal("{\"deletedCount\":1}", await deleted.Content.ReadAsStringAsync());
            Assert.Equal("p1/P/0/PRIMARY/ACTIVE/a | p1/P/1/GALLERY/ARCHIVED/b | p1/P/2/GALLERY/ARCHIVED/c", await SnapAsync(card));
            Assert.Equal(2, await VersionAsync(card));
            Assert.Null(await WithDbAsync(db => db.ProductSizeCharts.AsNoTracking().Where(x => x.Id == chartId).Select(x => x.FileAssetId).SingleAsync()));
        }
    }

    [PostgreSqlFact]
    public async Task DeleteItem_ArchivesThePictureInTheWholeFamilyAndAnswersTheVersions()
    {
        var family = await NewFamilyAsync();
        var (p1, _) = await NewCardAsync(family, "Aile 1");
        var (p2, _) = await NewCardAsync(family, "Aile 2");
        var (lone, _) = await NewCardAsync(await NewFamilyAsync(), "Yalnız");
        var a = await NewAssetAsync("a");
        var b = await NewAssetAsync("b");
        var remote = await NewAssetAsync("remote", "PRODUCT_MEDIA_URL", "https://cdn.example.com/aile/r.jpg");
        await NewMediaAsync(p1, a, 0, "ORDERED_PRIMARY");
        await NewMediaAsync(p1, b, 1, "ORDERED_GALLERY");
        await NewMediaAsync(p2, a, 0, "PRIMARY");
        await NewMediaAsync(p2, remote, 1, "GALLERY");
        await NewMediaAsync(lone, a, 0, "PRIMARY");
        var chartId = Guid.CreateVersion7();
        await WithDbAsync(async db =>
        {
            db.ProductSizeCharts.Add(new ProductSizeChart { Id = chartId, TenantId = fixture.TenantId, ProductId = p1.Id, FileAssetId = a.Id, UpdatedAt = DateTimeOffset.UtcNow.AddDays(-1) });
            await db.SaveChangesAsync();
        });
        var (client, csrf) = await AdminAsync();
        using (client)
        {
            HttpRequestMessage Delete(Guid productId, string? url, long? version = 1) => Keyed(HttpMethod.Delete, "/api/v1/files/product-media-item", csrf, new { productId, url }, version);
            using var noMatch = new HttpRequestMessage(HttpMethod.Delete, "/api/v1/files/product-media-item") { Content = JsonContent.Create(new { productId = p1.Id, url = UrlOf(a) }), Headers = { { "X-CSRF-TOKEN", csrf }, { "Idempotency-Key", Guid.NewGuid().ToString() } } };
            await ExpectProblemAsync(await client.SendAsync(noMatch), (HttpStatusCode)428, "PRECONDITION_REQUIRED");
            await ExpectProblemAsync(await client.SendAsync(Delete(Guid.NewGuid(), UrlOf(a))), HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND");
            using var stale = await client.SendAsync(Delete(p1.Id, UrlOf(a), 9));
            Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
            Assert.Equal("\"v1\"", stale.Headers.ETag?.Tag);
            Assert.Equal("PRECONDITION_FAILED", (await ApiTestHost.ProblemAsync(stale)).GetProperty("code").GetString());
            await ExpectProblemAsync(await client.SendAsync(Delete(p1.Id, "http://not-https.example.com/x.jpg")), HttpStatusCode.UnprocessableEntity, "PRODUCT_MEDIA_URL_INVALID");
            await ExpectProblemAsync(await client.SendAsync(Delete(p1.Id, "https://cdn.example.com/yok.jpg")), HttpStatusCode.NotFound, "PRODUCT_MEDIA_NOT_FOUND");
            await ExpectProblemAsync(await client.SendAsync(Delete(p1.Id, $"/api/v1/files/product-media/{Guid.NewGuid():D}/content")), HttpStatusCode.NotFound, "PRODUCT_MEDIA_NOT_FOUND");
            // Active as a file, but not on any card of this family.
            var stray = await NewAssetAsync("stray");
            await ExpectProblemAsync(await client.SendAsync(Delete(p1.Id, UrlOf(stray))), HttpStatusCode.NotFound, "PRODUCT_MEDIA_NOT_FOUND");
            Assert.Equal("p1/P/0/ORDERED_PRIMARY/ACTIVE/a | p1/P/1/ORDERED_GALLERY/ACTIVE/b | p2/P/0/PRIMARY/ACTIVE/a | p2/P/1/GALLERY/ACTIVE/remote", await SnapAsync(p1, p2));

            using var deleted = await client.SendAsync(Delete(p1.Id, UrlOf(a)));
            Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
            Assert.Equal("\"v2\"", deleted.Headers.ETag?.Tag);
            var body = await deleted.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(["deletedCount", "version", "productVersions"], body.EnumerateObject().Select(x => x.Name).ToArray());
            Assert.Equal((2, 2L), (body.GetProperty("deletedCount").GetInt32(), body.GetProperty("version").GetInt64()));
            Assert.Equal(new Dictionary<string, long> { [p1.Id.ToString("D")] = 2, [p2.Id.ToString("D")] = 2 }, body.GetProperty("productVersions").EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetInt64()));
            Assert.Equal("p1/P/0/ORDERED_PRIMARY/ARCHIVED/a | p1/P/1/ORDERED_GALLERY/ACTIVE/b | p2/P/0/PRIMARY/ARCHIVED/a | p2/P/1/GALLERY/ACTIVE/remote", await SnapAsync(p1, p2));
            Assert.Equal("p1/P/0/PRIMARY/ACTIVE/a", await SnapAsync(lone));
            Assert.Equal((1L, null as Guid?), (await VersionAsync(lone), await WithDbAsync(db => db.ProductSizeCharts.AsNoTracking().Where(x => x.Id == chartId).Select(x => x.FileAssetId).SingleAsync())));

            // A linked address is named by itself, not by a file route.
            using var remoteDeleted = await client.SendAsync(Delete(p2.Id, "https://cdn.example.com/aile/r.jpg", 2));
            Assert.Equal(HttpStatusCode.OK, remoteDeleted.StatusCode);
            Assert.Equal("{\"deletedCount\":1,\"version\":3,\"productVersions\":{\"" + p2.Id.ToString("D") + "\":3}}", await remoteDeleted.Content.ReadAsStringAsync());
        }
    }

    // ---- family reorder

    [PostgreSqlFact]
    public async Task FamilyReorder_ByUrlPlansEveryScopeAndAnswersTheCounts()
    {
        var family = await NewFamilyAsync();
        var (p1, v1) = await NewCardAsync(family, "Sıra 1");
        var (p2, _) = await NewCardAsync(family, "Sıra 2");
        var a = await NewAssetAsync("a");
        var b = await NewAssetAsync("b");
        var c = await NewAssetAsync("c");
        await NewMediaAsync(p1, a, 0, "ORDERED_PRIMARY");
        await NewMediaAsync(p1, b, 1, "ORDERED_GALLERY");
        await NewMediaAsync(p1, c, 2, "ORDERED_GALLERY", "ARCHIVED");
        await NewMediaAsync(p1, b, 0, "PRIMARY", variantId: v1.Id);
        await NewMediaAsync(p2, b, 0, "ORDERED_PRIMARY");
        await NewMediaAsync(p2, a, 1, "ORDERED_GALLERY");
        var (client, csrf) = await AdminAsync();
        using (client)
        {
            HttpRequestMessage Reorder(object body) => Keyed(HttpMethod.Put, "/api/v1/files/product-media-family-reorder", csrf, body);
            await ExpectProblemAsync(await client.SendAsync(Reorder(new { productId = p1.Id, urlsInOrder = new[] { "" } })), HttpStatusCode.UnprocessableEntity, "PRODUCT_MEDIA_REORDER_INVALID");
            await ExpectProblemAsync(await client.SendAsync(Reorder(new { productId = p1.Id, urlsInOrder = new[] { UrlOf(a), UrlOf(a) } })), HttpStatusCode.UnprocessableEntity, "PRODUCT_MEDIA_REORDER_INVALID");
            await ExpectProblemAsync(await client.SendAsync(Reorder(new { productId = Guid.NewGuid(), urlsInOrder = new[] { UrlOf(a) } })), HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND");
            await ExpectProblemAsync(await client.SendAsync(Reorder(new { productId = p1.Id, urlsInOrder = new[] { UrlOf(a), "https://cdn.example.com/yok.jpg" } })), HttpStatusCode.Conflict, "PRODUCT_MEDIA_REORDER_STALE");

            // An empty list keeps the current order and writes it out in its own spacing; a second ask changes nothing.
            const string Normalized = "p1/P/0/ORDERED_PRIMARY/ACTIVE/a | p1/P/6/ORDERED_GALLERY/ACTIVE/b | p1/P/12/ORDERED_GALLERY/ARCHIVED/c | p1/V/6/ORDERED_PRIMARY/ACTIVE/b | p2/P/0/ORDERED_PRIMARY/ACTIVE/a | p2/P/6/ORDERED_GALLERY/ACTIVE/b";
            using var empty = await client.SendAsync(Reorder(new { productId = p1.Id, urlsInOrder = Array.Empty<string>() }));
            Assert.Equal("{\"changedProductCount\":2,\"changedGalleryCount\":3}", await empty.Content.ReadAsStringAsync());
            Assert.Equal(Normalized, await SnapAsync(p1, p2));
            Assert.Equal((2L, 2L), (await VersionAsync(p1), await VersionAsync(p2)));
            using var same = await client.SendAsync(Reorder(new { productId = p1.Id, urlsInOrder = new[] { UrlOf(a), UrlOf(b) } }));
            Assert.Equal("{\"changedProductCount\":0,\"changedGalleryCount\":0}", await same.Content.ReadAsStringAsync());
            Assert.Equal(Normalized, await SnapAsync(p1, p2));
            Assert.Equal((2L, 2L), (await VersionAsync(p1), await VersionAsync(p2)));

            using var changed = await client.SendAsync(Reorder(new { productId = p1.Id, urlsInOrder = new[] { UrlOf(b), UrlOf(a) } }));
            Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
            Assert.Equal("{\"changedProductCount\":2,\"changedGalleryCount\":3}", await changed.Content.ReadAsStringAsync());
            Assert.Equal("p1/P/0/ORDERED_PRIMARY/ACTIVE/b | p1/P/6/ORDERED_GALLERY/ACTIVE/a | p1/P/12/ORDERED_GALLERY/ARCHIVED/c | p1/V/0/ORDERED_PRIMARY/ACTIVE/b | p2/P/0/ORDERED_PRIMARY/ACTIVE/b | p2/P/6/ORDERED_GALLERY/ACTIVE/a", await SnapAsync(p1, p2));
            Assert.Equal((3L, 3L), (await VersionAsync(p1), await VersionAsync(p2)));
        }
    }

    [PostgreSqlFact]
    public async Task FamilyReorder_ByPositionMovesTheOtherCardsGalleries()
    {
        var family = await NewFamilyAsync();
        var (p1, _) = await NewCardAsync(family, "Konum 1");
        var (p2, _) = await NewCardAsync(family, "Konum 2");
        var (bare, _) = await NewCardAsync(await NewFamilyAsync(), "Konum yalnız");
        var a = await NewAssetAsync("a");
        var b = await NewAssetAsync("b");
        var c = await NewAssetAsync("c");
        await NewMediaAsync(p2, a, 0, "ORDERED_PRIMARY");
        await NewMediaAsync(p2, b, 1, "ORDERED_GALLERY");
        await NewMediaAsync(p2, c, 2, "ORDERED_GALLERY");
        var (client, csrf) = await AdminAsync();
        using (client)
        {
            HttpRequestMessage Reorder(Guid productId, int? source, int? target) => Keyed(HttpMethod.Put, "/api/v1/files/product-media-family-reorder", csrf, new { productId, sourceIndex = source, targetIndex = target });
            await ExpectProblemAsync(await client.SendAsync(Reorder(p1.Id, null, null)), HttpStatusCode.UnprocessableEntity, "PRODUCT_MEDIA_REORDER_INVALID");
            await ExpectProblemAsync(await client.SendAsync(Reorder(p1.Id, 1, 1000)), HttpStatusCode.UnprocessableEntity, "PRODUCT_MEDIA_REORDER_INVALID");
            await ExpectProblemAsync(await client.SendAsync(Reorder(Guid.NewGuid(), 0, 1)), HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND");
            using var alone = await client.SendAsync(Reorder(bare.Id, 0, 1));
            Assert.Equal("{\"changedProductCount\":0,\"changedGalleryCount\":0}", await alone.Content.ReadAsStringAsync());
            using var outOfRange = await client.SendAsync(Reorder(p1.Id, 7, 8));
            Assert.Equal("{\"changedProductCount\":0,\"changedGalleryCount\":0}", await outOfRange.Content.ReadAsStringAsync());
            Assert.Equal(1L, await VersionAsync(p2));

            using var moved = await client.SendAsync(Reorder(p1.Id, 0, 2));
            Assert.Equal("{\"changedProductCount\":1,\"changedGalleryCount\":1}", await moved.Content.ReadAsStringAsync());
            Assert.Equal("p1/P/0/ORDERED_PRIMARY/ACTIVE/b | p1/P/1/ORDERED_GALLERY/ACTIVE/c | p1/P/2/ORDERED_GALLERY/ACTIVE/a", await SnapAsync(p2));
            Assert.Equal((1L, 2L), (await VersionAsync(p1), await VersionAsync(p2)));
        }
    }

    // ---- Kaydet's reconcile

    [PostgreSqlFact]
    public async Task Reconcile_RefusesAsBeforeAndRewritesTheNamedScope()
    {
        var family = await NewFamilyAsync();
        var (card, variant) = await NewCardAsync(family, "Kaydet");
        var a = await NewAssetAsync("a");
        var b = await NewAssetAsync("b");
        var c = await NewAssetAsync("c");
        var gone = await NewAssetAsync("gone");
        var taken = await NewAssetAsync("taken", "PRODUCT_MEDIA", "https://cdn.example.com/class.jpg");
        await NewMediaAsync(card, a, 0, "ORDERED_PRIMARY");
        await NewMediaAsync(card, b, 1, "ORDERED_GALLERY");
        await NewMediaAsync(card, c, 2, "ORDERED_GALLERY", "ARCHIVED");
        await NewMediaAsync(card, a, 0, "PRIMARY", variantId: variant.Id);
        var (client, csrf) = await AdminAsync();
        using (client)
        {
            HttpRequestMessage Reconcile(object body) => Keyed(HttpMethod.Put, "/api/v1/files/product-media-reconcile", csrf, body);
            object Items(params (string Url, int Sort)[] items) => items.Select(x => new { url = x.Url, sortOrder = x.Sort }).ToArray();
            await ExpectProblemAsync(await client.SendAsync(Reconcile(new { productId = card.Id, items = Items((UrlOf(a), 0), (UrlOf(b), 0)) })), HttpStatusCode.UnprocessableEntity, "PRODUCT_MEDIA_RECONCILE_INVALID");
            await ExpectProblemAsync(await client.SendAsync(Reconcile(new { productId = card.Id, items = Items((UrlOf(a), 1000)) })), HttpStatusCode.UnprocessableEntity, "PRODUCT_MEDIA_RECONCILE_INVALID");
            await ExpectProblemAsync(await client.SendAsync(Reconcile(new { productId = Guid.NewGuid(), items = Items((UrlOf(a), 0)) })), HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND");
            await ExpectProblemAsync(await client.SendAsync(Reconcile(new { productId = card.Id, variantId = Guid.NewGuid(), items = Items((UrlOf(a), 0)) })), HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND");
            await ExpectProblemAsync(await client.SendAsync(Reconcile(new { productId = card.Id, items = Items(("http://cdn.example.com/x.jpg", 0)) })), HttpStatusCode.UnprocessableEntity, "PRODUCT_MEDIA_URL_INVALID");
            await ExpectProblemAsync(await client.SendAsync(Reconcile(new { productId = card.Id, items = Items((UrlOf(gone), 0)) })), HttpStatusCode.NotFound, "PRODUCT_MEDIA_NOT_FOUND");
            await ExpectProblemAsync(await client.SendAsync(Reconcile(new { productId = card.Id, items = Items((taken.RelativePath, 0)) })), HttpStatusCode.Conflict, "PRODUCT_MEDIA_URL_CONFLICT");
            Assert.Equal("p1/P/0/ORDERED_PRIMARY/ACTIVE/a | p1/P/1/ORDERED_GALLERY/ACTIVE/b | p1/P/2/ORDERED_GALLERY/ARCHIVED/c | p1/V/0/PRIMARY/ACTIVE/a", await SnapAsync(card));
            Assert.Equal(1L, await VersionAsync(card));

            // The same list again: nothing is written.
            using var same = await client.SendAsync(Reconcile(new { productId = card.Id, items = Items((UrlOf(a), 0), (UrlOf(b), 1)) }));
            Assert.Equal("{\"productId\":\"" + card.Id.ToString("D") + "\",\"variantId\":null,\"mediaCount\":2}", await same.Content.ReadAsStringAsync());
            Assert.Equal(1L, await VersionAsync(card));

            // Swap, add a linked address, drop nothing yet.
            using var swapped = await client.SendAsync(Reconcile(new { productId = card.Id, items = Items((UrlOf(b), 0), (UrlOf(a), 1), ("https://cdn.example.com/kaydet/n.jpg", 2)), altText = " Alt " }));
            Assert.Equal(HttpStatusCode.OK, swapped.StatusCode);
            Assert.Equal("{\"productId\":\"" + card.Id.ToString("D") + "\",\"variantId\":null,\"mediaCount\":3}", await swapped.Content.ReadAsStringAsync());
            var rows = await WithDbAsync(db => db.ProductMedia.AsNoTracking().Where(x => x.ProductId == card.Id && x.VariantId == null).OrderBy(x => x.SortOrder).ToListAsync());
            Assert.Equal(["0/ORDERED_PRIMARY/ACTIVE/Alt", "1/ORDERED_GALLERY/ACTIVE/Alt", "2/ORDERED_GALLERY/ACTIVE/Alt"], rows.Select(x => $"{x.SortOrder}/{x.MediaRole}/{x.Status}/{x.AltText}").ToArray());
            Assert.Equal([b.Id, a.Id], rows.Take(2).Select(x => x.FileAssetId).ToArray());
            var added = await WithDbAsync(db => db.FileAssets.AsNoTracking().SingleAsync(x => x.Id == rows[2].FileAssetId));
            Assert.Equal(("PRODUCT_MEDIA_URL", "https://cdn.example.com/kaydet/n.jpg", "n.jpg"), (added.Classification, added.RelativePath, added.OriginalNameSafe));
            Assert.Equal(2L, await VersionAsync(card));

            // A variant's scope is its own list: plain roles.
            using var scoped = await client.SendAsync(Reconcile(new { productId = card.Id, variantId = variant.Id, items = Items((UrlOf(a), 0), (UrlOf(b), 1)) }));
            Assert.Equal("{\"productId\":\"" + card.Id.ToString("D") + "\",\"variantId\":\"" + variant.Id.ToString("D") + "\",\"mediaCount\":2}", await scoped.Content.ReadAsStringAsync());
            var variantRows = await WithDbAsync(db => db.ProductMedia.AsNoTracking().Where(x => x.ProductId == card.Id && x.VariantId == variant.Id).OrderBy(x => x.SortOrder).ToListAsync());
            Assert.Equal(["0/PRIMARY/ACTIVE/" + a.Id, "1/GALLERY/ACTIVE/" + b.Id], variantRows.Select(x => $"{x.SortOrder}/{x.MediaRole}/{x.Status}/{x.FileAssetId}").ToArray());

            // Fewer pictures: the rest are archived; none: all archived.
            using var fewer = await client.SendAsync(Reconcile(new { productId = card.Id, items = Items((UrlOf(a), 0)) }));
            Assert.Equal("{\"productId\":\"" + card.Id.ToString("D") + "\",\"variantId\":null,\"mediaCount\":1}", await fewer.Content.ReadAsStringAsync());
            var left = await WithDbAsync(db => db.ProductMedia.AsNoTracking().Where(x => x.ProductId == card.Id && x.VariantId == null).ToListAsync());
            Assert.Equal((1, 2), (left.Count(x => x.Status == "ACTIVE"), left.Count(x => x.Status == "ARCHIVED")));
            Assert.Equal(a.Id, left.Single(x => x.Status == "ACTIVE").FileAssetId);
        }
    }
}
