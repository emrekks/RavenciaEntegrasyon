using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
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

// What a workspace's package allows (tenant plan 5.1, TenantQuotas), asked where a store, a product, a person or a picture is added. An
// import: TrendyolImportRegressionPostgreSqlTests.AnImportOverTheProductLimit_WritesNothing_UnlessItIsOnlyCounted.
[Collection("postgres-integration")]
public sealed class TenantQuotaPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    // Counting only is the default: every addition goes on. Enforced, each is refused with the reason and writes nothing.
    [PostgreSqlTheory]
    [InlineData(null)]
    [InlineData("shadow")]
    [InlineData("enforce")]
    public async Task AFullWorkspaceTakesNothingMore_OnlyOnceItIsEnforced(string? mode)
    {
        var refuses = mode == "enforce";
        await MarkAsync(host: false);
        var (active, archived, disabled) = await FillAsync();
        await using var app = AppIn(mode);
        var (client, csrf) = await SignInAsync(app);
        using var _ = client;

        await ExpectAsync(refuses, "mağaza sınırı", Keyed(HttpMethod.Post, "/api/v1/connections", new { displayName = "Yeni Mağaza", environment = "STAGE", externalStoreId = Digits(), apiVersion = "V2", platformCode = "TRENDYOL", apiKey = "anahtar", apiSecret = "gizli" }), HttpStatusCode.Created);
        var before = await ProductsAsync();
        await ExpectAsync(refuses, "ürün sınırı", Keyed(HttpMethod.Post, "/api/v1/products", new
        {
            title = "Yeni Kart",
            description = "Açıklama",
            status = "DRAFT",
            variants = new[] { new { sku = $"SKU-{Guid.NewGuid():N}", modelCode = $"M-{Guid.NewGuid():N}", defaultListPrice = 120m, defaultSalePrice = 100m } }
        }), HttpStatusCode.Created);
        Assert.Equal(before + (refuses ? 0 : 1), await ProductsAsync());
        await ExpectAsync(refuses, "ürün sınırı", Keyed(HttpMethod.Post, "/api/v1/products/bulk-status", new { productIds = new[] { archived }, status = "ACTIVE" }), HttpStatusCode.OK);
        Assert.Equal(refuses ? ProductStatus.Archived : ProductStatus.Active, await StatusAsync(archived));
        await ExpectAsync(refuses, "kullanıcı sınırı", Keyed(HttpMethod.Post, "/api/v1/settings/users", new { email = $"yeni-{Guid.NewGuid():N}@example.invalid", displayName = "Yeni Kişi", role = "OPERATIONS", password = ApiEndToEndFixture.Password }), HttpStatusCode.OK);
        await ExpectAsync(refuses, "kullanıcı sınırı", Keyed(HttpMethod.Put, $"/api/v1/settings/users/{disabled}/status", new { active = true, password = ApiEndToEndFixture.Password }), HttpStatusCode.NoContent);
        using var picture = new ByteArrayContent([137, 80, 78, 71, 13, 10, 26, 10, .. Guid.NewGuid().ToByteArray()]);
        picture.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        using var form = new MultipartFormDataContent { { picture, "file", "yeni.png" }, { new StringContent(active.ToString()), "productId" } };
        var upload = Keyed(HttpMethod.Post, "/api/v1/files/product-media", null);
        upload.Content = form;
        await ExpectAsync(refuses, "dosya alanı doldu", upload, HttpStatusCode.Created);

        HttpRequestMessage Keyed(HttpMethod method, string path, object? body)
        {
            var request = ApiTestHost.Json(method, path, csrf, body);
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            return request;
        }

        async Task ExpectAsync(bool refused, string reason, HttpRequestMessage request, HttpStatusCode otherwise)
        {
            using var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == (refused ? HttpStatusCode.Conflict : otherwise), $"{request.RequestUri} {response.StatusCode} {body}");
            if (!refused) return;
            Assert.Contains(TenantQuotas.ReachedCode, body, StringComparison.Ordinal);
            Assert.Contains(reason, JsonSerializer.Deserialize<JsonElement>(body).ToString(), StringComparison.Ordinal);
            Assert.Contains(TenantQuotas.WhatToDo, JsonSerializer.Deserialize<JsonElement>(body).ToString(), StringComparison.Ordinal);
        }
    }

    // Many additions at the same moment: each kind takes its one free place once, whoever asks first.
    [PostgreSqlFact]
    public async Task AdditionsAtTheSameMomentNeverShareTheLastPlace()
    {
        await MarkAsync(host: false);
        var (active, archived, disabled) = await FillAsync();
        await using (var scope = fixture.Host!.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(fixture.TenantId))
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.TenantQuotas.SingleAsync(row => row.TenantId == fixture.TenantId);
            row.Overrides = row.Overrides with { Stores = 2, Products = 2, Users = row.Overrides.Users + 1 };
            await db.SaveChangesAsync();
        }
        await using var app = AppIn("enforce");
        var (client, csrf) = await SignInAsync(app);
        using var _ = client;

        Assert.Equal(1, await TogetherAsync(n => (HttpMethod.Post, "/api/v1/connections", new { displayName = $"Yeni {n}", environment = "STAGE", externalStoreId = Digits(), apiVersion = "V2", platformCode = "TRENDYOL", apiKey = "k", apiSecret = "s" })));
        // New cards, and the archived one opened from the list at the same time.
        Assert.Equal(1, await TogetherAsync(n => n == 0
            ? (HttpMethod.Post, "/api/v1/products/bulk-status", (object)new { productIds = new[] { archived }, status = "ACTIVE" })
            : (HttpMethod.Post, "/api/v1/products", new { title = $"Kart {n}", description = "Açıklama", status = "DRAFT", variants = new[] { new { sku = $"SKU-{Guid.NewGuid():N}", modelCode = $"M-{Guid.NewGuid():N}", defaultListPrice = 120m, defaultSalePrice = 100m } } })));
        Assert.Equal(1, await TogetherAsync(n => n == 0
            ? (HttpMethod.Put, $"/api/v1/settings/users/{disabled}/status", (object)new { active = true, password = ApiEndToEndFixture.Password })
            : (HttpMethod.Post, "/api/v1/settings/users", new { email = $"yeni-{Guid.NewGuid():N}@example.invalid", displayName = "Yeni Kişi", role = "OPERATIONS", password = ApiEndToEndFixture.Password })));

        async Task<int> TogetherAsync(Func<int, (HttpMethod Method, string Path, object Body)> addition)
        {
            var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(async n =>
            {
                var (method, path, body) = addition(n);
                using var request = ApiTestHost.Json(method, path, csrf, body);
                request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                using var response = await client.SendAsync(request);
                return (response.IsSuccessStatusCode, Text: $"{path} {response.StatusCode} {await response.Content.ReadAsStringAsync()}");
            }));
            Assert.All(answers.Where(answer => !answer.IsSuccessStatusCode), answer => Assert.Contains(TenantQuotas.ReachedCode, answer.Text, StringComparison.Ordinal));
            return answers.Count(answer => answer.IsSuccessStatusCode);
        }
    }

    // Every way the editor and the list have to open a card waits for the addition under way: a new colour's card, one taken out of the archive.
    [PostgreSqlTheory]
    [InlineData("colour")]
    [InlineData("editor")]
    [InlineData("list")]
    public async Task ACardOpenedWhileAnotherIsAdded_WaitsForIt(string way)
    {
        await MarkAsync(host: false);
        var (_, archived, _) = await FillAsync();
        await using var app = AppIn("enforce");
        await using var scope = app.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(fixture.TenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var model = $"R{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        var family = way == "colour" ? await FamilyAsync() : Guid.Empty;
        var row = await db.TenantQuotas.SingleAsync(row => row.TenantId == fixture.TenantId);
        row.Overrides = row.Overrides with { Products = way == "colour" ? 4 : 2 };
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var catalog = scope.ServiceProvider.GetRequiredService<ICatalogService>();

        await using var other = app.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(fixture.TenantId);
        var held = (await TenantQuotas.HoldAsync(other.ServiceProvider.GetRequiredService<AppDbContext>(), fixture.TenantId, TenantQuotaKind.Products, CancellationToken.None))!;
        var opening = Task.Run(OpenAsync);
        for (var tries = 0; tries < 200 && !opening.IsCompleted && await PlaceLocksAsync(TenantQuotaKind.Products, granted: false) == 0; tries++) await Task.Delay(50);
        Assert.False(opening.IsCompleted, "It did not wait.");
        await held.DisposeAsync();
        await opening;
        Assert.Equal(0, await PlaceLocksAsync(TenantQuotaKind.Products, granted: true));

        async Task OpenAsync()
        {
            if (way == "list")
            {
                Assert.Equal(1, (await catalog.BulkSetFieldAsync(fixture.TenantId, new([archived], "status", "ACTIVE", false), CancellationToken.None)).Value!.UpdatedCount);
                return;
            }
            var shown = (await catalog.GetProductAsync(fixture.TenantId, way == "colour" ? family : archived, CancellationToken.None)).Value!;
            var code = $"Y{Guid.NewGuid():N}"[..14].ToUpperInvariant();
            var saved = await catalog.UpdateProductAsync(fixture.TenantId, shown.Id, shown.Version, way == "colour"
                ? new(shown.Title, shown.Description, shown.BrandId, shown.CategoryId, VariantsToCreate: [new(code, code, model, new Dictionary<string, string> { ["Renk"] = "Mavi", ["Beden"] = "S" }, Desi: 1m, DefaultListPrice: 120m, DefaultSalePrice: 100m)])
                : new(shown.Title, shown.Description, shown.BrandId, shown.CategoryId, Status: "ACTIVE"), CancellationToken.None);
            Assert.True(saved.Succeeded, saved.Error?.Message);
        }

        // Two cards of one model, a colour each: a third colour gets a card of its own.
        async Task<Guid> FamilyAsync()
        {
            var now = DateTimeOffset.UtcNow;
            var like = await db.Products.AsNoTracking().Where(card => card.TenantId == fixture.TenantId && card.Status == ProductStatus.Active).FirstAsync();
            var category = await db.Categories.AsNoTracking().Select(row => row.Id).FirstAsync();
            var ids = new List<Guid>();
            foreach (var colour in new[] { "Siyah", "Beyaz" })
            {
                var (id, code) = (Guid.CreateVersion7(), $"Z{Guid.NewGuid():N}"[..14].ToUpperInvariant());
                ids.Add(id);
                db.Products.Add(new Product { Id = id, TenantId = fixture.TenantId, Title = $"{model} {colour}", Description = "Açıklama", CategoryId = category, BrandId = like.BrandId, VatRate = 10m, VatInclusion = "INCLUDED", DeliveryDays = 1, WarrantyMonths = 0, DefaultListPrice = 120m, DefaultSalePrice = 100m, Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now });
                db.ProductVariants.Add(new ProductVariant { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ProductId = id, Sku = code, SkuNormalized = code, Barcode = code, BarcodeNormalized = code, ModelCode = model, OptionSignature = $"Renk: {colour} | Beden: S", Desi = 1m, DefaultListPrice = 120m, DefaultSalePrice = 100m, Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now });
            }
            await db.SaveChangesAsync();
            return ids[0];
        }
    }

    // A request given up while it waits (a tab closed) may be given the lock at that very moment: the pooled connection must not keep it.
    [PostgreSqlFact]
    public async Task AWaitGivenUpAtTheMomentItEnds_LeavesNoLockBehind()
    {
        await MarkAsync(host: false);
        await FillAsync();
        await using var app = AppIn("enforce");
        var scopes = app.Services.GetRequiredService<IServiceScopeFactory>();
        for (var round = 0; round < 150; round++)
        {
            await using var first = scopes.CreateTenantScope(fixture.TenantId);
            await using var second = scopes.CreateTenantScope(fixture.TenantId);
            var held = (await HoldAsync(first, CancellationToken.None))!;
            using var stop = new CancellationTokenSource();
            var waiting = Task.Run(async () => { try { return await HoldAsync(second, stop.Token); } catch (OperationCanceledException) { return null; } });
            await Task.Delay(5);
            var release = Task.Run(async () => await held.DisposeAsync());
            if (round % 3 == 1) await Task.Yield();
            if (round % 3 == 2) await Task.Delay(1);
            await stop.CancelAsync();
            await release;
            if (await waiting is { } got) await got.DisposeAsync();
            Assert.Equal(0, await PlaceLocksAsync(TenantQuotaKind.Stores, granted: true));
        }

        Task<IAsyncDisposable?> HoldAsync(AsyncServiceScope scope, CancellationToken cancellationToken) =>
            TenantQuotas.HoldAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), fixture.TenantId, TenantQuotaKind.Stores, cancellationToken);
    }

    private async Task<long> PlaceLocksAsync(TenantQuotaKind kind, bool granted)
    {
        await using var connection = new Npgsql.NpgsqlConnection(PostgreSqlTenantIsolationFixture.ConnectionString());
        await connection.OpenAsync();
        await using var count = new Npgsql.NpgsqlCommand("SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND granted = @granted AND ((classid::bigint << 32) | objid::bigint) = hashtextextended(@key, 0)", connection);
        count.Parameters.AddWithValue("granted", granted);
        count.Parameters.AddWithValue("key", $"tenant-quota:{fixture.TenantId:N}:{kind}");
        return (long)(await count.ExecuteScalarAsync())!;
    }

    // The editor's save: a card taken out of the archive needs a place, one put there gives its own back.
    [PostgreSqlFact]
    public async Task TheEditorAndTheBulkField_CountTheCardsTheyOpen()
    {
        await MarkAsync(host: false);
        var (active, archived, _) = await FillAsync();
        await using var app = AppIn("enforce");
        await using var scope = app.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(fixture.TenantId);
        var catalog = scope.ServiceProvider.GetRequiredService<ICatalogService>();
        async Task<ServiceResult<ProductView>> SaveStatusAsync(Guid id, string status)
        {
            var shown = (await catalog.GetProductAsync(fixture.TenantId, id, CancellationToken.None)).Value!;
            return await catalog.UpdateProductAsync(fixture.TenantId, id, shown.Version, new(shown.Title, shown.Description, shown.BrandId, shown.CategoryId, Status: status), CancellationToken.None);
        }

        Assert.Equal(TenantQuotas.ReachedCode, (await SaveStatusAsync(archived, "ACTIVE")).Error?.Code);
        Assert.Equal(ProductStatus.Archived, await StatusAsync(archived));
        var bulk = await catalog.BulkSetFieldAsync(fixture.TenantId, new([archived], "status", "ACTIVE", false), CancellationToken.None);
        Assert.Contains("ürün sınırı", Assert.Single(bulk.Value!.Failures).Message, StringComparison.Ordinal);
        Assert.Equal(ProductStatus.Archived, await StatusAsync(archived));

        Assert.True((await SaveStatusAsync(active, "ARCHIVED")).Succeeded);
        Assert.True((await SaveStatusAsync(archived, "ACTIVE")).Succeeded);

        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.ChangeTracker.Clear();
        db.Products.Add(new Product { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, Title = "Yeni Renk", Status = ProductStatus.Active });
        Assert.NotNull(await TenantQuotas.ProductSaveRefusalAsync(db, fixture.TenantId, CancellationToken.None));
        (await db.Products.SingleAsync(product => product.Id == archived)).Status = ProductStatus.Archived;
        Assert.Null(await TenantQuotas.ProductSaveRefusalAsync(db, fixture.TenantId, CancellationToken.None));
    }

    // The installation's own workspace has no limit, nor has anyone while nobody can tell which it is; a changed limit is read within a minute.
    [PostgreSqlFact]
    public async Task TheInstallationsOwnWorkspaceHasNoLimit_AndAChangedLimitIsReadWithinAMinute()
    {
        await MarkAsync(host: true);
        await FillAsync();
        await using var app = AppIn("enforce");
        await using var scope = app.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(fixture.TenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        foreach (var kind in Enum.GetValues<TenantQuotaKind>()) Assert.Null(await TenantQuotas.RefusalAsync(db, fixture.TenantId, kind, 1_000_000_000_000, CancellationToken.None));

        var clock = new PushClock(DateTimeOffset.UtcNow);
        var quotas = new TenantQuotas(enforces: true, clock);
        await HostMarker.ForgetAsync(db, fixture.TenantId);
        Assert.Null(await quotas.LimitsAsync(db, fixture.TenantId, CancellationToken.None));
        await MarkAsync(host: false);
        Assert.Null(await quotas.LimitsAsync(db, fixture.TenantId, CancellationToken.None));
        clock.Now += TimeSpan.FromMinutes(1);
        var limits = (await quotas.LimitsAsync(db, fixture.TenantId, CancellationToken.None))!;
        var package = await db.WorkspacePackages.AsNoTracking().OrderBy(row => row.Position).FirstAsync();
        // The workspace's own numbers win; the rest is its package's.
        Assert.Equal((1, 1, 4, 1, package.Limits.Jobs), (limits.Stores, limits.Products, limits.Users, limits.StorageGb, limits.Jobs));
        await db.TenantQuotas.Where(row => row.TenantId == fixture.TenantId).ExecuteDeleteAsync();
        Assert.Equal(limits, await quotas.LimitsAsync(db, fixture.TenantId, CancellationToken.None));
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.Equal(package.Limits, await quotas.LimitsAsync(db, fixture.TenantId, CancellationToken.None));
    }

    // n11 and Pazarama answer with one row a size and the import merges a product's rows: a product with one size in the panel is not new,
    // whichever row comes first. A refusal clears what was read, so a retry reads afresh.
    [PostgreSqlFact]
    public async Task AnImportCountsProducts_NotTheRowsOfTheirSizes()
    {
        await MarkAsync(host: false);
        var (active, _, _) = await FillAsync();
        await using var app = AppIn("enforce");
        await using var scope = app.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(fixture.TenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var held = await db.ProductVariants.Where(row => row.ProductId == active).Select(row => row.Sku).SingleAsync();
        var store = await db.PlatformConnections.Where(row => row.TenantId == fixture.TenantId && row.Status == "DRAFT").Select(row => row.Id).SingleAsync();
        Task AskAsync(Guid run) => ProductImportLimit.RefuseAsync(db, fixture.TenantId, store, run, CancellationToken.None);

        await AskAsync(await StageAsync(("main:1", "YENI-S"), ("main:1", held), ("main:1", "YENI-L")));
        var over = await StageAsync(("main:1", held), ("main:2", "YENI-2S"), ("main:2", "YENI-2M"));
        var refused = await Assert.ThrowsAsync<JobProcessingException>(() => AskAsync(over));
        Assert.StartsWith("Hiçbir ürün aktarılmadı. ", refused.Result.ErrorSummary, StringComparison.Ordinal);
        Assert.Contains("eklenmek istenen 1.", refused.Result.ErrorSummary, StringComparison.Ordinal);
        Assert.EndsWith(TenantQuotas.WhatToDo, refused.Result.ErrorSummary, StringComparison.Ordinal);
        Assert.False(await db.ProductImportStagingRecords.AnyAsync(row => row.JobId == over) || await db.ProductImportSessions.AnyAsync(row => row.JobId == over));

        async Task<Guid> StageAsync(params (string Product, string Sku)[] rows)
        {
            var (run, now) = (Guid.CreateVersion7(), DateTimeOffset.UtcNow);
            db.ProductImportSessions.Add(new ProductImportSession { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ConnectionId = store, JobId = run, Phase = "READY", CreatedAt = now, UpdatedAt = now });
            foreach (var (row, order) in rows.Select((row, order) => (row, order)))
            {
                var size = new RemoteCatalogVariant(row.Sku, row.Sku, null, null, new Dictionary<string, string>(), false, 100m, null, 20m, 1m, "TRY", "{}");
                var snapshot = new RemoteCatalogProduct(row.Product, null, "Bluz", "", null, null, null, null, [], [size], "{}");
                db.ProductImportStagingRecords.Add(new ProductImportStagingRecord { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ConnectionId = store, JobId = run, ModelKey = row.Product, ExternalProductId = row.Product, SnapshotHash = Guid.NewGuid().ToString("N"), SnapshotJson = JsonSerializer.Serialize(snapshot), ReceivedOrder = order, State = "STAGED", CreatedAt = now });
            }
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            return run;
        }
    }

    // Ayarlar › Paketim: every role reads the package and the use of the workspace it is signed in to, counted as the limits are, and of no other one.
    [PostgreSqlFact]
    public async Task AWorkspaceReadsItsOwnPackageAlone()
    {
        const string path = "/api/v1/settings/package";
        await MarkAsync(host: false);
        await FillAsync();
        using (var anybody = fixture.Host!.ClientFromOwnNetwork())
        using (var refused = await anybody.GetAsync(path)) Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTimeOffset.UtcNow;
        var other = new Tenant { Id = Guid.CreateVersion7(), Code = $"pk-{Guid.NewGuid():N}"[..20], DisplayName = "Başka Firma", CreatedAt = now, UpdatedAt = now };
        db.Tenants.Add(other);
        db.TenantQuotas.Add(new TenantQuota { TenantId = other.Id, Overrides = WorkspaceLimitOverrides.None with { Stores = 77 }, UpdatedAt = now });
        await db.SaveChangesAsync();
        var people = await db.TenantMemberships.CountAsync(row => row.TenantId == fixture.TenantId && row.Status == RecordStatus.Active);
        var name = await db.WorkspacePackages.OrderBy(row => row.Position).Select(row => row.Name).FirstAsync();

        var (client, _, signIn) = await fixture.SignInAsync(MembershipRole.ReadOnly, ownNetwork: true);
        using (client)
        using (signIn)
        {
            foreach (var asked in new[] { path, $"{path}?tenantId={other.Id}&id={other.Id}" })
            {
                var package = await client.GetFromJsonAsync<JsonElement>(asked);
                Assert.Equal(["packageName", "products", "storageBytes", "stores", "users"], package.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
                Assert.Equal(name, package.GetProperty("packageName").GetString());
                Assert.Equal([(1, 1), (1, 1), (people, people), (TenantQuotas.Gigabyte, TenantQuotas.Gigabyte)], new[] { "stores", "products", "users", "storageBytes" }
                    .Select(part => (package.GetProperty(part).GetProperty("used").GetInt64(), package.GetProperty(part).GetProperty("limit").GetInt64())));
            }
            using (var route = await client.GetAsync($"{path}/{other.Id}")) Assert.False(route.IsSuccessStatusCode);

            // The installation's own workspace has none.
            await MarkAsync(host: true);
            using var none = await client.GetAsync(path);
            Assert.Equal((HttpStatusCode.NotFound, "WORKSPACE_WITHOUT_PACKAGE"), (none.StatusCode, (await ApiTestHost.ProblemAsync(none)).GetProperty("code").GetString()));
        }
    }

    // The reason ends with what to do and, once the administrator wrote it, how to reach them.
    [PostgreSqlFact]
    public async Task AReasonEndsWithWhomToAsk()
    {
        await MarkAsync(host: false);
        await FillAsync();
        await using var app = AppIn("enforce");
        await using var scope = app.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(fixture.TenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.EndsWith(TenantQuotas.WhatToDo, await TenantQuotas.RefusalAsync(db, fixture.TenantId, TenantQuotaKind.Stores, 1, CancellationToken.None), StringComparison.Ordinal);
        Assert.Equal(PlatformContactOutcome.Done, await scope.ServiceProvider.GetRequiredService<PlatformContact>().SaveAsync("0500 000 00 00", 0, await db.Users.Select(user => user.Id).FirstAsync(), "test", CancellationToken.None));
        Assert.EndsWith($"{TenantQuotas.WhatToDo} İletişim: 0500 000 00 00", await TenantQuotas.RefusalAsync(db, fixture.TenantId, TenantQuotaKind.Stores, 1, CancellationToken.None), StringComparison.Ordinal);
    }

    [Fact]
    public void AReasonSaysTheLimitAndTheUse()
    {
        Assert.Equal("Paketinizin ürün sınırı yetmiyor: en çok 1.000, kullanılan 990, eklenmek istenen 25. Arşivdeki ürünler sayılmaz.", TenantQuotas.Message(TenantQuotaKind.Products, 1_000, 990, 25));
        Assert.Equal("Paketinizin dosya alanı doldu: en çok 5 GB, kullanılan 4,98 GB. Faturalar, kargo etiketleri ve iade kanıtları kaydedilmeye devam eder.",
            TenantQuotas.Message(TenantQuotaKind.Storage, 5 * TenantQuotas.Gigabyte, (long)(4.98 * TenantQuotas.Gigabyte), 1));
    }

    // One request of the workspace's screens at once and one second a query: the screens that open together all answer, one after the other, and
    // a query that takes longer ends with a reason. Counted only, or in the installation's own workspace, the same query runs to its end.
    [PostgreSqlTheory]
    [InlineData("shadow", false)]
    [InlineData("enforce", false)]
    [InlineData("enforce", true)]
    public async Task AScreenWaitsForItsPlace_AndItsLongQueryIsCut_OnlyOnceEnforced(string mode, bool host)
    {
        await MarkAsync(host);
        await using (var scope = fixture.Host!.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(fixture.TenantId))
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.TenantQuotas.Where(row => row.TenantId == fixture.TenantId).ExecuteDeleteAsync();
            db.TenantQuotas.Add(new TenantQuota { TenantId = fixture.TenantId, Overrides = WorkspaceLimitOverrides.None with { PanelRequests = 1, QuerySeconds = 1 }, UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        await using var app = AppIn(mode);
        var (client, _) = await SignInAsync(app);
        using var signedIn = client;
        var together = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => client.GetAsync("/api/v1/reports/ad-report")));
        Assert.All(together, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));

        await using var blocker = new Npgsql.NpgsqlConnection(PostgreSqlTenantIsolationFixture.ConnectionString());
        await blocker.OpenAsync();
        await using var held = await blocker.BeginTransactionAsync();
        await using (var hold = new Npgsql.NpgsqlCommand("LOCK TABLE catalog.ad_report_files IN ACCESS EXCLUSIVE MODE", blocker, held)) await hold.ExecuteNonQueryAsync();
        var read = client.GetAsync("/api/v1/reports/ad-report");
        var cut = mode == "enforce" && !host;
        if (!cut) await Task.Delay(TimeSpan.FromSeconds(2.5));
        if (!cut) await held.RollbackAsync();
        using var answer = await read;
        var body = await answer.Content.ReadAsStringAsync();
        Assert.True(answer.StatusCode == (cut ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK), $"{answer.StatusCode} {body}");
        Assert.Equal(cut, body.Contains(PanelRequestShare.TooLongCode, StringComparison.Ordinal));
        if (cut) Assert.Contains("1 saniyede okunamadı", JsonSerializer.Deserialize<JsonElement>(body).ToString(), StringComparison.Ordinal);
    }

    // Once another workspace is open beside the installation's, its deliveries have an allowance of their own: the installation's stays whole.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnothersDeliveriesDoNotTakeTheInstallationsPlaces(bool enforced)
    {
        await MarkAsync(host: true);
        var (own, route) = (Guid.NewGuid(), Guid.NewGuid());
        await using var scope = fixture.Host!.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(fixture.TenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var other = new Tenant { Id = Guid.CreateVersion7(), Code = $"yan-{Guid.NewGuid():N}"[..20], DisplayName = "Yan", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        db.Tenants.Add(other);
        await db.SaveChangesAsync();
        var store = new PlatformConnection { Id = Guid.CreateVersion7(), PublicId = own, TenantId = fixture.TenantId, PlatformCode = "TRENDYOL", Environment = "STAGE", DisplayName = "Mağaza", ExternalStoreId = Digits(), ApiVersion = "v1", Status = "DRAFT" };
        db.PlatformConnections.Add(store);
        await db.SaveChangesAsync();
        var scopes = new FirstReadFails(fixture.Host!.Services.GetRequiredService<IServiceScopeFactory>());
        var addresses = new OwnWebhookAddresses(new TenantQuotas(enforced, TimeProvider.System), TimeProvider.System, scopes);
        // A reading that fails spoils neither the delivery nor the minute: the next delivery reads again.
        await addresses.RefreshAsync();
        Assert.Equal(enforced, scopes.Failed);
        Assert.False(addresses.IsAnothers(route));
        await new WebhookRouteLookup(db, addresses).ActiveRouteTenantAsync(route, "yok", CancellationToken.None);
        Assert.Equal((false, enforced), (addresses.IsAnothers(own), addresses.IsAnothers(route)));

        using var limiter = MarketplaceHub.Api.Marketplace.WebhookRateLimits.Concurrency();
        await using var services = new ServiceCollection().AddSingleton(addresses).BuildServiceProvider();
        var leases = Enumerable.Range(0, 100).Select(_ => limiter.AttemptAcquire(PanelRequestShareTests.Delivery(services, route))).ToList();
        Assert.Equal(enforced ? MarketplaceHub.Api.Marketplace.WebhookRateLimits.OthersConcurrentDeliveries : MarketplaceHub.Api.Marketplace.WebhookRateLimits.ConcurrentDeliveries, leases.Count(lease => lease.IsAcquired));
        Assert.Equal(enforced, limiter.AttemptAcquire(PanelRequestShareTests.Delivery(services, own)).IsAcquired);
    }

    // The workspace beside the installation's own has its package's catalog allowance; the installation's own has none, and sees the shared counts alone.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyAWorkspaceBesideTheInstallationsHasAHepsiburadaAllowance(bool host)
    {
        await MarkAsync(host);
        var scopes = fixture.Host!.Services.GetRequiredService<IServiceScopeFactory>();
        await using var scope = scopes.CreateTenantScope(fixture.TenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.TenantQuotas.Where(row => row.TenantId == fixture.TenantId).ExecuteDeleteAsync();
        db.TenantQuotas.Add(new TenantQuota { TenantId = fixture.TenantId, Overrides = WorkspaceLimitOverrides.None with { CatalogRequests = 7 }, UpdatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        var share = new MarketplaceHub.Infrastructure.Adapters.Hepsiburada.HepsiburadaCatalogShare(scopes, new TenantQuotas(true, TimeProvider.System), TimeProvider.System);
        var place = await share.PlaceAsync(fixture.TenantId, CancellationToken.None);
        var asked = MarketplaceHub.Infrastructure.Adapters.Hepsiburada.HepsiburadaCatalogShare.Buckets(fixture.TenantId, place, new(OwnAsks: true, Slowed: false));
        Assert.Equal(host ? [] : [($"hepsiburada:workspace-{fixture.TenantId:N}:catalog", 7), ("hepsiburada:workspaces:catalog", 60)], asked);

        var store = new PlatformConnection { Id = Guid.CreateVersion7(), PublicId = Guid.NewGuid(), TenantId = fixture.TenantId, PlatformCode = "HEPSIBURADA", Environment = "STAGE", DisplayName = "Mağaza", ExternalStoreId = Digits(), ApiVersion = "V1.0", Status = "DRAFT", LastSuccessAt = DateTimeOffset.UtcNow };
        db.PlatformConnections.Add(store);
        await db.SaveChangesAsync();
        await MarketplaceHub.Infrastructure.Jobs.QuotaBucketOwners.RecordAsync(db, store.Id, ["hepsiburada:egress:catalog", "hepsiburada:workspaces:catalog", $"hepsiburada:workspace-{fixture.TenantId:N}:catalog"], DateTimeOffset.UtcNow, CancellationToken.None);
        var card = await scope.ServiceProvider.GetRequiredService<IQueueHealthService>().QuotaAsync(fixture.TenantId, CancellationToken.None);
        Assert.Contains(card, row => row.Bucket == "HEPSIBURADA:CATALOG_WORKSPACE");
        Assert.Equal(host, card.Any(row => row.Shared));

        // The installation sees what the others take together, though none of its own requests does.
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.rate_limit_bucket_connections WHERE \"ConnectionId\" = {store.Id}");
        await scope.ServiceProvider.GetRequiredService<MarketplaceHub.Infrastructure.Adapters.ISharedRateLimiter>().TryTakeAsync("hepsiburada:workspaces:catalog", 12, 0.8, CancellationToken.None);
        card = await scope.ServiceProvider.GetRequiredService<IQueueHealthService>().QuotaAsync(fixture.TenantId, CancellationToken.None);
        Assert.Equal(host, card.Any(row => row.Bucket == "HEPSIBURADA:CATALOG_WORKSPACES"));
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.rate_limit_usage WHERE \"Key\" = {"hepsiburada:workspaces:catalog"}");
    }

    private sealed class FirstReadFails(IServiceScopeFactory scopes) : IServiceScopeFactory
    {
        public bool Failed { get; private set; }

        public IServiceScope CreateScope()
        {
            if (Failed) return scopes.CreateScope();
            Failed = true;
            throw new TimeoutException("no connection");
        }
    }

    private WebApplicationFactory<SessionAuthMiddleware> AppIn(string? mode) => fixture.Host!.WithWebHostBuilder(builder => { if (mode is not null) builder.UseSetting(TenantQuotas.SwitchKey, mode); });

    private async Task<(HttpClient Client, string Csrf)> SignInAsync(WebApplicationFactory<SessionAuthMiddleware> app)
    {
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Add(ApiTestHost.ClientAddressHeader, $"198.19.{Random.Shared.Next(255)}.{Random.Shared.Next(1, 255)}");
        var csrf = await fixture.Host!.CsrfAsync(client);
        using var signIn = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email = fixture.Email(MembershipRole.Owner), password = ApiEndToEndFixture.Password }));
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        return (client, csrf);
    }

    private static string Digits() => Random.Shared.NextInt64(1_000_000, 9_999_999).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private async Task MarkAsync(bool host)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (host) { await HostMarker.SetAsync(db, fixture.TenantId); return; }
        var other = new Tenant { Id = Guid.CreateVersion7(), Code = $"host-{Guid.NewGuid():N}"[..20], DisplayName = "Kurulum", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        db.Tenants.Add(other);
        await db.SaveChangesAsync();
        await HostMarker.SetAsync(db, other.Id);
    }

    // One store, one card, the fixture's people but one and a gigabyte of files: exactly what the workspace's own limits allow, and one card in the archive.
    private async Task<(Guid Active, Guid Archived, Guid Disabled)> FillAsync()
    {
        await using var scope = fixture.Host!.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(fixture.TenantId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (tenant, now) = (fixture.TenantId, DateTimeOffset.UtcNow);
        await db.ProductMedia.Where(row => row.TenantId == tenant).ExecuteDeleteAsync();
        await db.FileAssets.Where(row => row.TenantId == tenant).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenant).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, "DELETED"));
        await db.Products.Where(row => row.TenantId == tenant).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, ProductStatus.Archived));
        var operations = fixture.Email(MembershipRole.Operations);
        var disabled = await db.Users.Where(user => user.Email == operations).Select(user => user.Id).SingleAsync();
        var members = await db.TenantMemberships.Where(row => row.TenantId == tenant).ToListAsync();
        foreach (var member in members) member.Status = member.UserId == disabled ? RecordStatus.Disabled : RecordStatus.Active;
        var category = new Category { Id = Guid.CreateVersion7(), TenantId = tenant, Name = $"Bluz {now.Ticks}", NormalizedName = $"BLUZ {now.Ticks}", Path = $"Bluz {now.Ticks}", IsLeaf = true, IsActive = true, CreatedAt = now, UpdatedAt = now };
        var brand = new Brand { Id = Guid.CreateVersion7(), TenantId = tenant, Name = $"Marka {now.Ticks}", NormalizedName = $"MARKA {now.Ticks}", IsActive = true, CreatedAt = now, UpdatedAt = now };
        db.AddRange(category, brand);
        db.PlatformConnections.Add(new PlatformConnection { Id = Guid.CreateVersion7(), PublicId = Guid.NewGuid(), TenantId = tenant, PlatformCode = "TRENDYOL", Environment = "STAGE", DisplayName = "Mağaza", ExternalStoreId = Digits(), ApiVersion = "v1", Status = "DRAFT" });
        db.FileAssets.Add(new FileAsset { Id = Guid.CreateVersion7(), TenantId = tenant, Classification = "INVOICE", RelativePath = $"{tenant:N}/{Guid.NewGuid():N}", MimeType = "application/pdf", SizeBytes = TenantQuotas.Gigabyte, Sha256 = Guid.NewGuid().ToString("N"), Status = "ACTIVE", CreatedAt = now });
        await db.TenantQuotas.Where(row => row.TenantId == tenant).ExecuteDeleteAsync();
        db.TenantQuotas.Add(new TenantQuota { TenantId = tenant, Overrides = WorkspaceLimitOverrides.None with { Stores = 1, Products = 1, Users = members.Count - 1, StorageGb = 1 }, UpdatedAt = now });
        var cards = new[] { ProductStatus.Active, ProductStatus.Archived }.Select(status => Card(db, category.Id, brand.Id, status, now)).ToArray();
        await db.SaveChangesAsync();
        return (cards[0], cards[1], disabled);
    }

    private Guid Card(AppDbContext db, Guid categoryId, Guid brandId, ProductStatus status, DateTimeOffset now)
    {
        var (id, code) = (Guid.CreateVersion7(), $"Q{Guid.NewGuid():N}"[..14].ToUpperInvariant());
        db.Products.Add(new Product { Id = id, TenantId = fixture.TenantId, Title = $"Kart {code}", Description = "Açıklama", CategoryId = categoryId, BrandId = brandId, VatRate = 10m, VatInclusion = "INCLUDED", DeliveryDays = 1, WarrantyMonths = 0, DefaultListPrice = 120m, DefaultSalePrice = 100m, Status = status, CreatedAt = now, UpdatedAt = now });
        db.ProductVariants.Add(new ProductVariant { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ProductId = id, Sku = code, SkuNormalized = code, Barcode = code, BarcodeNormalized = code, ModelCode = code, OptionSignature = "Beden: S", Desi = 1m, DefaultListPrice = 120m, DefaultSalePrice = 100m, Status = status, CreatedAt = now, UpdatedAt = now });
        return id;
    }

    private async Task<int> ProductsAsync()
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Products.CountAsync(product => product.TenantId == fixture.TenantId);
    }

    private async Task<ProductStatus> StatusAsync(Guid id)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Products.Where(product => product.Id == id).Select(product => product.Status).SingleAsync();
    }
}
