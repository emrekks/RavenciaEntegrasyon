using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The authorization package of the 7 Dec 2026 review (B14B), through the real pipeline and PostgreSQL, role by role:
//   I01 deleting a product or a variant for good is the owner's and administrators', a draft card's also operations';
//       each deleted card or variant leaves an audit row naming who deleted it and when;
//   I03 product costs, profits, capital and profit rates reach every working role (the same bytes) and not READONLY;
//   I04 every working role reads and dismisses a shared notice for itself only;
//   W04 the realtime hub's negotiate answers a signed-in session only.
// The owner keeps every capability throughout.
[Collection("postgres-integration")]
public sealed class AuthorizationGatesApiTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private static readonly MembershipRole[] Working = [MembershipRole.Owner, MembershipRole.Administrator, MembershipRole.Operations, MembershipRole.Accounting];

    private async Task<(Guid ProductId, Guid VariantId)> SeedProductAsync(string label, decimal? cost, ProductStatus status = ProductStatus.Active, bool secondVariant = false)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTimeOffset.UtcNow;
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, Title = $"Yetki {label} {fixture.Run}", Description = "", VatRate = 10m, VatInclusion = "INCLUDED", DefaultListPrice = 0m, DefaultSalePrice = 0m, Status = status, CreatedAt = now, UpdatedAt = now, Version = 1 };
        ProductVariant Variant(string size)
        {
            var sku = $"YTK-{Guid.NewGuid():N}";
            return new ProductVariant { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ProductId = product.Id, Sku = sku, SkuNormalized = sku.Replace("-", "", StringComparison.Ordinal), OptionSignature = $"Beden: {size}", Status = status, CostPrice = cost, CreatedAt = now, UpdatedAt = now, Version = 1 };
        }
        var variant = Variant("M");
        db.Products.Add(product);
        db.ProductVariants.Add(variant);
        if (secondVariant) db.ProductVariants.Add(Variant("L"));
        await db.SaveChangesAsync();
        return (product.Id, variant.Id);
    }

    private async Task<Guid> UserIdAsync(MembershipRole role)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var email = fixture.Email(role);
        return await db.Users.Where(user => user.Email == email).Select(user => user.Id).SingleAsync();
    }

    private async Task<bool> ProductExistsAsync(Guid productId)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Products.AnyAsync(x => x.TenantId == fixture.TenantId && x.Id == productId);
    }

    private async Task<bool> VariantExistsAsync(Guid variantId)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().ProductVariants.AnyAsync(x => x.TenantId == fixture.TenantId && x.Id == variantId);
    }

    private async Task<AuditLog?> AuditAsync(string action, Guid target)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().AuditLogs.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == fixture.TenantId && x.Action == action && x.TargetId == target.ToString("D"));
    }

    private static HttpRequestMessage Keyed(HttpMethod method, string path, string csrf, object? body = null, long? version = null)
    {
        var request = ApiTestHost.Json(method, path, csrf, body);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        if (version is { } value) request.Headers.TryAddWithoutValidation("If-Match", $"\"v{value}\"");
        return request;
    }

    private static async Task<string?> CodeAsync(HttpResponseMessage response) =>
        response.IsSuccessStatusCode ? null : (await ApiTestHost.ProblemAsync(response)).GetProperty("code").GetString();

    // Deletes the card both ways (bulk-delete, then DELETE on the second) and answers the two status codes and error codes.
    private async Task<(HttpStatusCode Bulk, string? BulkCode, HttpStatusCode Single, string? SingleCode, HttpStatusCode Preview)> DeleteAsync(MembershipRole role, Guid bulkId, Guid singleId)
    {
        var (client, csrf, signIn) = await fixture.SignInAsync(role, ownNetwork: true);
        using (client)
        using (signIn)
        {
            Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
            using var preview = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/products/delete-preview", csrf, new { productIds = new[] { bulkId } }));
            using var bulk = await client.SendAsync(Keyed(HttpMethod.Post, "/api/v1/products/bulk-delete", csrf, new { productIds = new[] { bulkId } }));
            using var single = await client.SendAsync(Keyed(HttpMethod.Delete, $"/api/v1/products/{singleId}", csrf, version: 1));
            return (bulk.StatusCode, await CodeAsync(bulk), single.StatusCode, await CodeAsync(single), preview.StatusCode);
        }
    }

    // B14B-I01 and its review. Before: OPERATIONS deleted any card and nothing recorded who did. Now: OWNER and ADMINISTRATOR
    // delete any card, OPERATIONS draft cards only, ACCOUNTING and READONLY none (as before); every deletion is audited.
    [PostgreSqlFact]
    public async Task Products_are_deleted_by_the_owner_and_administrators_drafts_by_operations_too_and_each_deletion_is_audited()
    {
        var liveBulk = await SeedProductAsync("live-b", 10m);
        var liveSingle = await SeedProductAsync("live-s", 10m);
        foreach (var role in new[] { MembershipRole.Accounting, MembershipRole.ReadOnly })
        {
            var answer = await DeleteAsync(role, liveBulk.ProductId, liveSingle.ProductId);
            Assert.Equal((HttpStatusCode.Forbidden, "PERMISSION_DENIED", HttpStatusCode.Forbidden, "PERMISSION_DENIED", HttpStatusCode.Forbidden), answer);
        }
        // OPERATIONS: a card on sale is refused (its preview still answers), a draft is deleted and audited.
        Assert.Equal((HttpStatusCode.Forbidden, ProductDeleteService.NotDraftDeleteCode, HttpStatusCode.Forbidden, ProductDeleteService.NotDraftDeleteCode, HttpStatusCode.OK),
            await DeleteAsync(MembershipRole.Operations, liveBulk.ProductId, liveSingle.ProductId));
        Assert.True(await ProductExistsAsync(liveBulk.ProductId));
        Assert.True(await ProductExistsAsync(liveSingle.ProductId));
        Assert.Null(await AuditAsync(ProductDeleteService.ProductDeletedAuditAction, liveBulk.ProductId));
        var draftBulk = await SeedProductAsync("draft-b", 10m, ProductStatus.Draft);
        var draftSingle = await SeedProductAsync("draft-s", 10m, ProductStatus.Draft);
        Assert.Equal((HttpStatusCode.OK, null, HttpStatusCode.OK, null, HttpStatusCode.OK), await DeleteAsync(MembershipRole.Operations, draftBulk.ProductId, draftSingle.ProductId));
        var operations = await UserIdAsync(MembershipRole.Operations);
        foreach (var productId in new[] { draftBulk.ProductId, draftSingle.ProductId })
        {
            Assert.False(await ProductExistsAsync(productId));
            Assert.Equal(operations, (await AuditAsync(ProductDeleteService.ProductDeletedAuditAction, productId))!.ActorUserId);
        }

        foreach (var role in new[] { MembershipRole.Owner, MembershipRole.Administrator })
        {
            var bulk = await SeedProductAsync($"bulk-{role}", 30m);
            var single = await SeedProductAsync($"one-{role}", 20m);
            Assert.Equal((HttpStatusCode.OK, null, HttpStatusCode.OK, null, HttpStatusCode.OK), await DeleteAsync(role, bulk.ProductId, single.ProductId));
            var actor = await UserIdAsync(role);
            foreach (var productId in new[] { single.ProductId, bulk.ProductId })
            {
                Assert.False(await ProductExistsAsync(productId));
                var audit = (await AuditAsync(ProductDeleteService.ProductDeletedAuditAction, productId))!;
                Assert.Equal(actor, audit.ActorUserId);
                Assert.Equal("Product", audit.TargetType);
                Assert.True(audit.CreatedAt > DateTimeOffset.UtcNow.AddMinutes(-5));
                Assert.Contains("Yetki ", audit.Reason, StringComparison.Ordinal);
                Assert.Contains("1 varyant", audit.Reason, StringComparison.Ordinal);
                Assert.False(string.IsNullOrWhiteSpace(audit.CorrelationId));
            }
        }
    }

    // B14B review, variants: PATCH products/{id} with variantIdsToDelete deletes variants for good. Before: OPERATIONS deleted
    // any variant, unaudited. Now: OWNER and ADMINISTRATOR any, OPERATIONS a draft card's only, ACCOUNTING and READONLY none
    // (the route gate, as before); each deleted variant leaves a VARIANT_DELETED row with its actor.
    [PostgreSqlFact]
    public async Task Variants_are_deleted_by_the_owner_and_administrators_drafts_by_operations_too_and_each_is_audited()
    {
        async Task<(HttpStatusCode Status, string? Code)> PatchAsync(MembershipRole role, Guid productId, Guid variantId, string? status)
        {
            var (client, csrf, signIn) = await fixture.SignInAsync(role, ownNetwork: true);
            using (client)
            using (signIn)
            {
                var title = await TitleAsync(productId);
                using var request = Keyed(HttpMethod.Patch, $"/api/v1/products/{productId}", csrf, new { title, description = "", variantIdsToDelete = new[] { variantId }, status }, version: 1);
                using var answer = await client.SendAsync(request);
                return (answer.StatusCode, await CodeAsync(answer));
            }
        }

        var live = await SeedProductAsync("var-live", 10m, secondVariant: true);
        foreach (var role in new[] { MembershipRole.Accounting, MembershipRole.ReadOnly })
            Assert.Equal((HttpStatusCode.Forbidden, "PERMISSION_DENIED"), await PatchAsync(role, live.ProductId, live.VariantId, null));
        Assert.Equal((HttpStatusCode.Forbidden, ProductDeleteService.NotDraftDeleteCode), await PatchAsync(MembershipRole.Operations, live.ProductId, live.VariantId, null));
        Assert.True(await VariantExistsAsync(live.VariantId));
        Assert.Null(await AuditAsync(ProductDeleteService.VariantDeletedAuditAction, live.VariantId));

        var draft = await SeedProductAsync("var-draft", 10m, ProductStatus.Draft, secondVariant: true);
        Assert.Equal((HttpStatusCode.OK, null), await PatchAsync(MembershipRole.Operations, draft.ProductId, draft.VariantId, "DRAFT"));
        Assert.False(await VariantExistsAsync(draft.VariantId));
        Assert.Equal(await UserIdAsync(MembershipRole.Operations), (await AuditAsync(ProductDeleteService.VariantDeletedAuditAction, draft.VariantId))!.ActorUserId);

        foreach (var role in new[] { MembershipRole.Owner, MembershipRole.Administrator })
        {
            // A card on sale: past the delete rule; this seeded card then stops at the required fields every save of a card
            // on sale meets, so the deletion itself is shown on a draft below.
            var onSale = await SeedProductAsync($"var-live-{role}", 10m, secondVariant: true);
            Assert.Equal((HttpStatusCode.UnprocessableEntity, ProductRequiredFields.Code), await PatchAsync(role, onSale.ProductId, onSale.VariantId, null));
            var card = await SeedProductAsync($"var-{role}", 10m, ProductStatus.Draft, secondVariant: true);
            var answer = await PatchAsync(role, card.ProductId, card.VariantId, "DRAFT");
            Assert.True(answer.Status == HttpStatusCode.OK, $"{role}: {(int)answer.Status} {answer.Code}");
            Assert.False(await VariantExistsAsync(card.VariantId));
            var audit = (await AuditAsync(ProductDeleteService.VariantDeletedAuditAction, card.VariantId))!;
            Assert.Equal(await UserIdAsync(role), audit.ActorUserId);
            Assert.Equal("ProductVariant", audit.TargetType);
        }
    }

    // A report's text without the moment it was generated (generatedAt), which differs between two calls.
    private static string WithoutClock(string json) =>
        System.Text.RegularExpressions.Regex.Replace(json, "\"generatedAt\":\"[^\"]*\"", "\"generatedAt\":\"\"");

    private async Task<string> TitleAsync(Guid productId)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Products.Where(x => x.Id == productId).Select(x => x.Title).SingleAsync();
    }


    // B14B-I03. Before: READONLY read every variant's cost price in the product list and the product.
    [PostgreSqlFact]
    public async Task A_variants_cost_price_reaches_every_working_role_and_not_readonly()
    {
        var seeded = await SeedProductAsync("cost", 123.45m);
        foreach (var role in Working.Append(MembershipRole.ReadOnly))
        {
            var (client, _, signIn) = await fixture.SignInAsync(role, ownNetwork: true);
            using (client)
            using (signIn)
            {
                using var detail = await client.GetAsync($"/api/v1/products/{seeded.ProductId}");
                Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
                var variant = (await detail.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("variants").EnumerateArray().Single();
                Assert.Equal(seeded.VariantId, variant.GetProperty("id").GetGuid());
                using var list = await client.GetAsync($"/api/v1/products?search={Uri.EscapeDataString($"Yetki cost {fixture.Run}")}");
                Assert.Equal(HttpStatusCode.OK, list.StatusCode);
                var listed = (await list.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items").EnumerateArray().Single().GetProperty("variants").EnumerateArray().Single();
                // The list's variant shape never carried the cost (ProductViewBuilder.ListVariantShape), for any role.
                Assert.False(listed.TryGetProperty("costPrice", out _));
                if (role == MembershipRole.ReadOnly)
                {
                    Assert.Equal(JsonValueKind.Null, variant.GetProperty("costPrice").ValueKind);
                    // Everything else of the variant is still there.
                    Assert.False(string.IsNullOrEmpty(variant.GetProperty("sku").GetString()));
                }
                else
                    Assert.Equal(123.45m, variant.GetProperty("costPrice").GetDecimal());
            }
        }
    }

    // B14B-I04 and its review. Before: any working role marked a shared notice read (or dismissed it) for everyone. Now every
    // role that works in the panel marks its own view (OWNER and ADMINISTRATOR too: the panel has no "for everyone" action);
    // the notice's unread count falls for that person only; READONLY marks nothing (its bell stays in its browser, as before).
    [PostgreSqlFact]
    public async Task Every_working_role_marks_a_shared_notice_for_itself_only()
    {
        var key = $"job-alert:yetki-{Guid.NewGuid():N}";
        await using (var scope = fixture.Host!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = DateTimeOffset.UtcNow;
            db.PanelNotifications.Add(new PanelNotification { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, UserId = null, ClientKey = key, Severity = "ERROR", Category = "ATTENTION", Title = "İş Başarısız", Message = "Bir iş art arda başarısız oldu.", CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync();
        }

        async Task<(bool Read, bool Dismissed, int Unread)> ViewAsync(HttpClient client)
        {
            using var list = await client.GetAsync("/api/v1/notifications?limit=100");
            var row = (await list.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items").EnumerateArray().Single(item => item.GetProperty("clientKey").GetString() == key);
            using var summary = await client.GetAsync("/api/v1/notifications/summary");
            var unread = (await summary.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("unread").GetInt32();
            return (row.GetProperty("readAt").ValueKind != JsonValueKind.Null, row.GetProperty("dismissedAt").ValueKind != JsonValueKind.Null, unread);
        }

        var clients = new Dictionary<MembershipRole, (HttpClient Client, string Csrf)>();
        try
        {
            foreach (var role in Working.Append(MembershipRole.ReadOnly))
            {
                var (client, csrf, signIn) = await fixture.SignInAsync(role, ownNetwork: true);
                signIn.Dispose();
                clients[role] = (client, csrf);
            }
            var before = new Dictionary<MembershipRole, int>();
            foreach (var role in Working) before[role] = (await ViewAsync(clients[role].Client)).Unread;

            using (var refused = await clients[MembershipRole.ReadOnly].Client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/notifications/read", clients[MembershipRole.ReadOnly].Csrf, new { all = true })))
                Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

            foreach (var role in Working)
            {
                var (client, csrf) = clients[role];
                using (var read = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/notifications/read", csrf, new { clientKeys = new[] { key } })))
                    Assert.Equal(1, (await read.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("updated").GetInt32());
                Assert.Equal((true, false, before[role] - 1), await ViewAsync(client));
                // Everyone after this role in the list still sees it unread, with his counter unchanged.
                foreach (var other in Working.SkipWhile(item => item != role).Skip(1))
                    Assert.Equal((false, false, before[other]), await ViewAsync(clients[other].Client));
            }
            // Taking the read mark back and dismissing are per person too.
            var (operations, operationsCsrf) = clients[MembershipRole.Operations];
            using (var unread = await operations.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/notifications/unread", operationsCsrf, new { clientKeys = new[] { key } })))
                Assert.Equal(1, (await unread.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("updated").GetInt32());
            Assert.Equal((false, false, before[MembershipRole.Operations]), await ViewAsync(operations));
            using (var dismissed = await operations.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/notifications/dismiss", operationsCsrf, new { clientKeys = new[] { key } })))
                Assert.Equal(1, (await dismissed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("updated").GetInt32());
            Assert.True((await ViewAsync(operations)).Dismissed);
            Assert.False((await ViewAsync(clients[MembershipRole.Owner].Client)).Dismissed);
            // The notice's own whole-tenant marks were never set by a person.
            await using var check = fixture.Host!.Services.CreateAsyncScope();
            var row = await check.ServiceProvider.GetRequiredService<AppDbContext>().PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == fixture.TenantId && x.ClientKey == key);
            Assert.Equal((null, null), (row.ReadAt, row.DismissedAt));
        }
        finally
        {
            foreach (var (client, _) in clients.Values) client.Dispose();
        }
    }

    // B14B-I03 review: the reports through the pipeline, role by role. Every working role gets the very same bytes (as main:
    // CostProfitVisibility hands them the service's own answer); READONLY gets the stock report with its units and values but
    // no capital, and the other reports with no cost, profit or profit rate. A sort by profit is not an error for it.
    [PostgreSqlFact]
    public async Task Reports_keep_cost_and_profit_for_the_working_roles_and_leave_them_out_for_readonly()
    {
        var stocked = await SeedProductAsync("stock", 50m);
        await using (var scope = fixture.Host!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, VariantId = stocked.VariantId, LocationCode = "MAIN", OnHand = 4, Available = 4 });
            await db.SaveChangesAsync();
        }
        var day = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        string[] paths =
        [
            $"/api/v1/reports/stock?from={day}&to={day}",
            $"/api/v1/reports/sales?from={day}&to={day}",
            $"/api/v1/reports/order-profitability?from={day}&to={day}",
            "/api/v1/reports/profit-rate"
        ];
        var bodies = new Dictionary<MembershipRole, string[]>();
        foreach (var role in Working.Append(MembershipRole.ReadOnly))
        {
            var (client, _, signIn) = await fixture.SignInAsync(role, ownNetwork: true);
            using (client)
            using (signIn)
            {
                var answers = new string[paths.Length];
                for (var index = 0; index < paths.Length; index++)
                {
                    using var response = await client.GetAsync(paths[index]);
                    Assert.True(response.StatusCode == HttpStatusCode.OK, $"{role} {paths[index]}: {(int)response.StatusCode}");
                    answers[index] = WithoutClock(await response.Content.ReadAsStringAsync());
                }
                using (var sorted = await client.GetAsync($"/api/v1/reports/order-profitability?from={day}&to={day}&sort=profitOnCost&dir=desc"))
                    Assert.Equal(HttpStatusCode.OK, sorted.StatusCode);
                bodies[role] = answers;
            }
        }
        // The working roles: identical bytes but for the moment each was generated, capital counted (4 units × 50).
        foreach (var role in Working) Assert.Equal(bodies[MembershipRole.Owner], bodies[role]);
        JsonElement Summary(MembershipRole role) => JsonDocument.Parse(bodies[role][0]).RootElement.GetProperty("summary");
        Assert.True(Summary(MembershipRole.Owner).GetProperty("capital").GetDecimal() >= 200m);
        // READONLY: the same units and values, no capital, profit or margins.
        var readOnly = Summary(MembershipRole.ReadOnly);
        Assert.Equal(Summary(MembershipRole.Owner).GetProperty("units").GetDecimal(), readOnly.GetProperty("units").GetDecimal());
        Assert.Equal(0m, readOnly.GetProperty("capital").GetDecimal());
        foreach (var name in new[] { "capitalExVat", "profit", "margin", "profitOnCost" })
            Assert.Equal(JsonValueKind.Null, readOnly.GetProperty(name).ValueKind);
        var sales = JsonDocument.Parse(bodies[MembershipRole.ReadOnly][1]).RootElement;
        Assert.Equal(0m, sales.GetProperty("cost").GetProperty("costTotal").GetDecimal());
        Assert.Equal(JsonValueKind.Null, sales.GetProperty("costs").GetProperty("netVat").ValueKind);
        foreach (var month in JsonDocument.Parse(bodies[MembershipRole.ReadOnly][3]).RootElement.GetProperty("months").EnumerateArray())
            Assert.Equal(JsonValueKind.Null, month.GetProperty("rate").ValueKind);
    }

    // B14B-I04 review: for one person the bell's server notices (GET notifications/new-orders, the same rows the bell shows
    // and marks by key) and the Bildirim Merkezi counter (GET notifications/summary) read the same per-person marks, so a
    // mark made in either place shows in both at once, and a colleague's marks show in neither.
    [PostgreSqlFact]
    public async Task The_bell_notices_and_the_center_counter_agree_for_one_person()
    {
        var keys = new[] { $"{NewOrderNoticePolicy.KeyPrefix}agree-{Guid.NewGuid():N}", $"{NewOrderNoticePolicy.KeyPrefix}agree-{Guid.NewGuid():N}" };
        await using (var scope = fixture.Host!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = DateTimeOffset.UtcNow;
            foreach (var key in keys)
                db.PanelNotifications.Add(new PanelNotification { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, UserId = null, ClientKey = key, Severity = "SUCCESS", Category = "ORDER", Title = "Yeni Sipariş", Message = "1 yeni sipariş geldi.", CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync();
        }

        static async Task<(int BellUnread, int CenterUnread)> CountsAsync(HttpClient client, string[] keys)
        {
            using var bell = await client.GetAsync("/api/v1/notifications/new-orders");
            var rows = (await bell.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().Where(row => keys.Contains(row.GetProperty("clientKey").GetString())).ToList();
            Assert.Equal(keys.Length, rows.Count);
            using var summary = await client.GetAsync("/api/v1/notifications/summary");
            return (rows.Count(row => row.GetProperty("readAt").ValueKind == JsonValueKind.Null), (await summary.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("unread").GetInt32());
        }

        var (person, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Operations, ownNetwork: true);
        var (colleague, _, colleagueSignIn) = await fixture.SignInAsync(MembershipRole.Accounting, ownNetwork: true);
        using (person)
        using (signIn)
        using (colleague)
        using (colleagueSignIn)
        {
            var (personBell, personBefore) = await CountsAsync(person, keys);
            var (colleagueBell, colleagueBefore) = await CountsAsync(colleague, keys);
            Assert.Equal((2, 2), (personBell, colleagueBell));
            Assert.True(personBefore >= 2 && colleagueBefore >= 2);

            // Read in the bell (by key): one fewer in both of this person's counts, none in the colleague's.
            using (var read = await person.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/notifications/read", csrf, new { clientKeys = new[] { keys[0] } })))
                Assert.Equal(HttpStatusCode.OK, read.StatusCode);
            Assert.Equal((1, personBefore - 1), await CountsAsync(person, keys));
            Assert.Equal((2, colleagueBefore), await CountsAsync(colleague, keys));

            // "Tümünü Okundu İşaretle" in the center: both of this person's counts reach zero for these notices.
            using (var all = await person.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/notifications/read", csrf, new { all = true })))
                Assert.Equal(HttpStatusCode.OK, all.StatusCode);
            Assert.Equal((0, 0), await CountsAsync(person, keys));
            Assert.Equal((2, colleagueBefore), await CountsAsync(colleague, keys));
        }
    }

    private async Task<Guid> SeedConnectionAsync()
    {
        var id = Guid.CreateVersion7();
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.PlatformConnections.Add(new PlatformConnection
        {
            Id = id,
            TenantId = fixture.TenantId,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "TRENDYOL",
            Environment = "PRODUCTION",
            DisplayName = $"Yetki {id:N}",
            ExternalStoreId = $"store-{id:N}",
            Status = "ACTIVE",
            ApiVersion = "V1",
            SettingsJson = "{}",
            Version = 1
        });
        await db.SaveChangesAsync();
        return id;
    }

    // B14B second review: a draft is a plain draft (deletable by OPERATIONS) only without marketplace links, channel offers,
    // stock movements and order lines: a card imported FROM a marketplace with a field missing is a draft and yet listed,
    // stocked and selling. Bulk ids are all or nothing. The owner and administrators delete them all.
    [PostgreSqlFact]
    public async Task Operations_delete_plain_drafts_only_and_the_owner_deletes_tied_drafts()
    {
        var connectionId = await SeedConnectionAsync();
        var now = DateTimeOffset.UtcNow;
        async Task<(Guid ProductId, Guid VariantId)> DraftAsync(string label, Action<AppDbContext, Guid, Guid>? tie = null)
        {
            var card = await SeedProductAsync(label, 10m, ProductStatus.Draft, secondVariant: true);
            if (tie is null) return card;
            await using var scope = fixture.Host!.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            tie(db, card.ProductId, card.VariantId);
            await db.SaveChangesAsync();
            return card;
        }
        var imported = await DraftAsync("imported", (db, product, variant) =>
        {
            db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ConnectionId = connectionId, ProductId = product, ExternalId = $"ty-{product:N}", SyncStatus = "SYNCED", Version = 1 });
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ConnectionId = connectionId, VariantId = variant, ExternalId = $"ty-{variant:N}", Version = 1 });
        });
        var offered = await DraftAsync("offered", (db, _, variant) =>
            db.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ConnectionId = connectionId, VariantId = variant, ListPrice = 900m, SalePrice = 750m, Currency = "TRY", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE" }));
        var stocked = await DraftAsync("ledger", (db, _, variant) =>
        {
            var item = Guid.CreateVersion7();
            db.InventoryItems.Add(new InventoryItem { Id = item, TenantId = fixture.TenantId, VariantId = variant, LocationCode = "MAIN", OnHand = 1m, Available = 1m });
            db.StockLedgerEntries.Add(new StockLedgerEntry
            {
                Id = Guid.CreateVersion7(),
                TenantId = fixture.TenantId,
                InventoryItemId = item,
                MovementType = "MANUAL_ADJUSTMENT",
                QuantityDelta = 1m,
                SourceType = "MANUAL",
                SourceId = "seed",
                SourceEventId = $"seed-{item:N}",
                IdempotencyKey = $"seed-{item:N}",
                OccurredAt = now,
                RecordedAt = now,
                CorrelationId = "seed"
            });
        });
        var sold = await DraftAsync("sold", (db, _, variant) =>
        {
            var order = Guid.CreateVersion7();
            db.Orders.Add(new Order
            {
                Id = order,
                TenantId = fixture.TenantId,
                ConnectionId = connectionId,
                ExternalOrderId = $"o-{order:N}",
                OrderNumber = $"o-{order:N}",
                Currency = "TRY",
                GrossAmount = 100m,
                NetAmount = 100m,
                OrderedAt = now.AddDays(-2),
                LastRemoteModifiedAt = now.AddDays(-2),
                CustomerSnapshotJson = "{}",
                ShipmentAddressSnapshotJson = "{}",
                InvoiceAddressSnapshotJson = "{}",
                DerivedStatus = "NEW",
                CreatedAt = now,
                UpdatedAt = now,
                Version = 1
            }.Derived());
            db.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, OrderId = order, VariantId = variant, ExternalLineId = "line-1", Sku = "SKU", TitleSnapshot = "Ürün", OrderedQuantity = 1m, UnitPrice = 100m, VatRate = 10m, RawStatus = "Delivered", Version = 1 });
        });
        var plain = await DraftAsync("plain");
        var tied = new[] { imported, offered, stocked, sold };

        var (operations, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Operations, ownNetwork: true);
        using (operations)
        using (signIn)
        {
            foreach (var card in tied)
            {
                using (var single = await operations.SendAsync(Keyed(HttpMethod.Delete, $"/api/v1/products/{card.ProductId}", csrf, version: 1)))
                {
                    Assert.Equal(HttpStatusCode.Forbidden, single.StatusCode);
                    Assert.Equal(ProductDeleteService.DraftInUseDeleteCode, await CodeAsync(single));
                }
                // A tied draft's variant is not deleted through a save either.
                using (var save = await operations.SendAsync(Keyed(HttpMethod.Patch, $"/api/v1/products/{card.ProductId}", csrf, new { title = await TitleAsync(card.ProductId), description = "", variantIdsToDelete = new[] { card.VariantId }, status = "DRAFT" }, version: 1)))
                    Assert.Equal((HttpStatusCode.Forbidden, ProductDeleteService.DraftInUseDeleteCode), (save.StatusCode, await CodeAsync(save)));
            }
            // All or nothing: a plain draft with a tied one in the same request is not deleted either.
            using (var mixed = await operations.SendAsync(Keyed(HttpMethod.Post, "/api/v1/products/bulk-delete", csrf, new { productIds = new[] { plain.ProductId, imported.ProductId } })))
                Assert.Equal((HttpStatusCode.Forbidden, ProductDeleteService.DraftInUseDeleteCode), (mixed.StatusCode, await CodeAsync(mixed)));
            Assert.True(await ProductExistsAsync(plain.ProductId));
            using (var alone = await operations.SendAsync(Keyed(HttpMethod.Post, "/api/v1/products/bulk-delete", csrf, new { productIds = new[] { plain.ProductId } })))
                Assert.Equal(HttpStatusCode.OK, alone.StatusCode);
            Assert.False(await ProductExistsAsync(plain.ProductId));
            Assert.NotNull(await AuditAsync(ProductDeleteService.ProductDeletedAuditAction, plain.ProductId));
        }
        foreach (var card in tied) Assert.True(await ProductExistsAsync(card.ProductId));

        var (owner, ownerCsrf, ownerSignIn) = await fixture.SignInAsync(MembershipRole.Owner, ownNetwork: true);
        using (owner)
        using (ownerSignIn)
        using (var all = await owner.SendAsync(Keyed(HttpMethod.Post, "/api/v1/products/bulk-delete", ownerCsrf, new { productIds = tied.Select(card => card.ProductId).ToArray() })))
            Assert.Equal(HttpStatusCode.OK, all.StatusCode);
        foreach (var card in tied) Assert.False(await ProductExistsAsync(card.ProductId));
    }

    // B14B second review, the race: OPERATIONS deletes a plain draft while another save puts it on sale. The decision is made
    // under the card's lock, so the delete waits and then refuses (a met save, 409) instead of deleting the card on sale.
    [PostgreSqlFact]
    public async Task A_draft_put_on_sale_while_operations_delete_it_is_not_deleted()
    {
        var card = await SeedProductAsync("race", 10m, ProductStatus.Draft);
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var onSale = await db.Database.BeginTransactionAsync();
        await db.Products.Where(x => x.Id == card.ProductId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, ProductStatus.Active));

        var (operations, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Operations, ownNetwork: true);
        using (operations)
        using (signIn)
        {
            var deleting = operations.SendAsync(Keyed(HttpMethod.Post, "/api/v1/products/bulk-delete", csrf, new { productIds = new[] { card.ProductId } }));
            await UntilARequestWaitsFor(db);
            Assert.False(deleting.IsCompleted);
            await onSale.CommitAsync();
            using var answer = await deleting;
            Assert.Equal(HttpStatusCode.Conflict, answer.StatusCode);
        }
        Assert.True(await ProductExistsAsync(card.ProductId));
    }

    // Until a statement waits for a row the holder's open transaction has locked (its own backend, not any lock in the cluster).
    private async Task UntilARequestWaitsFor(AppDbContext holder)
    {
        var pid = (await holder.Database.SqlQuery<int>($"""SELECT pg_backend_pid() AS "Value" """).ToListAsync())[0];
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        for (var until = DateTime.UtcNow.AddSeconds(10); DateTime.UtcNow < until; await Task.Delay(25))
            if ((await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM pg_stat_activity WHERE {pid} = ANY(pg_blocking_pids(pid))""").ToListAsync())[0] > 0) return;
        Assert.Fail("No request waited for the held row.");
    }

    // B14B-I03 review: the tariff rows (both shapes), a promotion offer and Ürün Hareketleri through the pipeline. Every
    // working role gets the very same bytes, with the cost; READONLY gets the same rows without it.
    [PostgreSqlFact]
    public async Task Tariffs_promotions_and_product_activity_are_the_same_bytes_for_every_working_role()
    {
        var connectionId = Guid.CreateVersion7();
        var tariffId = Guid.CreateVersion7();
        var barcode = $"YTK{Guid.NewGuid():N}"[..20];
        var seeded = await SeedProductAsync("ident", 80m);
        await using (var scope = fixture.Host!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = DateTimeOffset.UtcNow;
            await db.ProductVariants.Where(x => x.Id == seeded.VariantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Barcode, barcode).SetProperty(x => x.BarcodeNormalized, barcode));
            db.PlatformConnections.Add(new PlatformConnection
            {
                Id = connectionId,
                TenantId = fixture.TenantId,
                PublicId = Guid.CreateVersion7(),
                PlatformCode = "TRENDYOL",
                Environment = "PRODUCTION",
                DisplayName = $"Yetki {connectionId:N}",
                ExternalStoreId = $"store-{connectionId:N}",
                Status = "ACTIVE",
                ApiVersion = "V1",
                SettingsJson = "{}",
                Version = 1
            });
            db.CommissionTariffs.Add(new CommissionTariff
            {
                Id = tariffId,
                TenantId = fixture.TenantId,
                ConnectionId = connectionId,
                PlatformCode = "TRENDYOL",
                PeriodStart = now.AddDays(-1),
                PeriodEnd = now.AddDays(6),
                PeriodText = "1 hafta",
                FileName = "tarife.xlsx",
                FileHash = $"yetki-{tariffId:N}",
                UploadedAt = now,
                RowCount = 1
            });
            db.CommissionTariffRows.Add(new CommissionTariffRow
            {
                Id = Guid.CreateVersion7(),
                TenantId = fixture.TenantId,
                TariffId = tariffId,
                Barcode = barcode,
                ModelCode = "MZ",
                ProductName = "Yetki Elbise",
                BasisPrice = 300m,
                CurrentRate = 15m,
                CurrentSalePrice = 300m
            });
            db.PromotionOfferFiles.Add(new PromotionOfferFile
            {
                Id = Guid.CreateVersion7(),
                TenantId = fixture.TenantId,
                ConnectionId = connectionId,
                PlatformCode = "TRENDYOL",
                Kind = PromotionOfferKinds.Plus,
                FileName = "plus.xlsx",
                FileHash = $"plus-{tariffId:N}",
                UploadedAt = now,
                RowCount = 1,
                RowsJson = JsonSerializer.Serialize(new[] { new PlusOfferRow(barcode, null, "MZ", "Yetki Elbise", "M", 4m, 300m, 300m, 15m, 280m, 12m, null) }, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            });
            db.ProductChangeEntries.Add(new ProductChangeEntry
            {
                Id = Guid.CreateVersion7(),
                TenantId = fixture.TenantId,
                ProductId = seeded.ProductId,
                VariantId = seeded.VariantId,
                Kind = ProductChangeKinds.Field,
                Field = ProductChangeFields.Cost,
                PreviousValue = "70,00",
                NewValue = "80,00",
                Source = "EDITOR",
                CorrelationId = "yetki",
                OccurredAt = now
            });
            await db.SaveChangesAsync();
        }
        string[] paths =
        [
            $"/api/v1/connections/{connectionId}/commission-tariffs/{tariffId}/rows",
            $"/api/v1/connections/{connectionId}/commission-tariffs/{tariffId}/rows?shape=compact",
            $"/api/v1/connections/{connectionId}/promotion-offers/PLUS",
            $"/api/v1/product-activity?search={Uri.EscapeDataString($"Yetki ident {fixture.Run}")}&kinds=INFO"
        ];
        var bodies = new Dictionary<MembershipRole, string[]>();
        foreach (var role in Working.Append(MembershipRole.ReadOnly))
        {
            var (client, _, signIn) = await fixture.SignInAsync(role, ownNetwork: true);
            using (client)
            using (signIn)
            {
                var answers = new string[paths.Length];
                for (var index = 0; index < paths.Length; index++)
                {
                    using var response = await client.GetAsync(paths[index]);
                    Assert.True(response.StatusCode == HttpStatusCode.OK, $"{role} {paths[index]}: {(int)response.StatusCode}");
                    answers[index] = WithoutClock(await response.Content.ReadAsStringAsync());
                }
                bodies[role] = answers;
            }
        }
        foreach (var role in Working) Assert.Equal(bodies[MembershipRole.Owner], bodies[role]);
        var owner = bodies[MembershipRole.Owner];
        var reader = bodies[MembershipRole.ReadOnly];
        // The working roles see the cost (80) in the tariff row, the Plus offer and the activity row; READONLY does not.
        Assert.Equal(80m, JsonDocument.Parse(owner[0]).RootElement.GetProperty("items")[0].GetProperty("costPrice").GetDecimal());
        Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(reader[0]).RootElement.GetProperty("items")[0].GetProperty("costPrice").ValueKind);
        Assert.Equal(80m, JsonDocument.Parse(owner[2]).RootElement.GetProperty("plus")[0].GetProperty("costPrice").GetDecimal());
        Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(reader[2]).RootElement.GetProperty("plus")[0].GetProperty("costPrice").ValueKind);
        var ownerActivity = JsonDocument.Parse(owner[3]).RootElement.GetProperty("items").EnumerateArray().Single(row => row.GetProperty("field").GetString() == ProductChangeFields.Cost);
        var readerActivity = JsonDocument.Parse(reader[3]).RootElement.GetProperty("items").EnumerateArray().Single(row => row.GetProperty("field").GetString() == ProductChangeFields.Cost);
        Assert.Equal(("70,00", "80,00"), (ownerActivity.GetProperty("previousValue").GetString(), ownerActivity.GetProperty("newValue").GetString()));
        Assert.Equal(("***", "***"), (readerActivity.GetProperty("previousValue").GetString(), readerActivity.GetProperty("newValue").GetString()));
    }

    // B14B-W04. Before: the negotiate step answered without a session and the hub aborted the connection afterwards.
    [PostgreSqlFact]
    public async Task The_realtime_hub_negotiates_with_every_signed_in_role_and_refuses_a_visitor()
    {
        using (var visitor = fixture.Host!.CreateClient())
        using (var refused = await visitor.PostAsync("/hubs/operations/negotiate?negotiateVersion=1", null))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            Assert.Equal("AUTHENTICATION_REQUIRED", (await ApiTestHost.ProblemAsync(refused)).GetProperty("code").GetString());
        }
        foreach (var role in Working.Append(MembershipRole.ReadOnly))
        {
            var (client, _, signIn) = await fixture.SignInAsync(role, ownNetwork: true);
            using (client)
            using (signIn)
            using (var negotiated = await client.PostAsync("/hubs/operations/negotiate?negotiateVersion=1", null))
            {
                Assert.True(negotiated.StatusCode == HttpStatusCode.OK, $"{role}: {(int)negotiated.StatusCode}");
                Assert.False(string.IsNullOrEmpty((await negotiated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("connectionToken").GetString()));
            }
        }
    }
}
