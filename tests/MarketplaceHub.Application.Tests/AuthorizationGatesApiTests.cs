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
//   I01 deleting a product for good (DELETE products/{id}, POST products/bulk-delete) and its preview are the owner's and
//       administrators', and each deleted card leaves a PRODUCT_DELETED audit row naming who deleted it and when;
//   I03 a variant's cost price reaches every working role and not READONLY;
//   I04 a shared notice is marked read or dismissed only by the owner and administrators;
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
        Assert.Equal((HttpStatusCode.Forbidden, CatalogService.NotDraftDeleteCode, HttpStatusCode.Forbidden, CatalogService.NotDraftDeleteCode, HttpStatusCode.OK),
            await DeleteAsync(MembershipRole.Operations, liveBulk.ProductId, liveSingle.ProductId));
        Assert.True(await ProductExistsAsync(liveBulk.ProductId));
        Assert.True(await ProductExistsAsync(liveSingle.ProductId));
        Assert.Null(await AuditAsync(CatalogService.ProductDeletedAuditAction, liveBulk.ProductId));
        var draftBulk = await SeedProductAsync("draft-b", 10m, ProductStatus.Draft);
        var draftSingle = await SeedProductAsync("draft-s", 10m, ProductStatus.Draft);
        Assert.Equal((HttpStatusCode.OK, null, HttpStatusCode.OK, null, HttpStatusCode.OK), await DeleteAsync(MembershipRole.Operations, draftBulk.ProductId, draftSingle.ProductId));
        var operations = await UserIdAsync(MembershipRole.Operations);
        foreach (var productId in new[] { draftBulk.ProductId, draftSingle.ProductId })
        {
            Assert.False(await ProductExistsAsync(productId));
            Assert.Equal(operations, (await AuditAsync(CatalogService.ProductDeletedAuditAction, productId))!.ActorUserId);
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
                var audit = (await AuditAsync(CatalogService.ProductDeletedAuditAction, productId))!;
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
        Assert.Equal((HttpStatusCode.Forbidden, CatalogService.NotDraftDeleteCode), await PatchAsync(MembershipRole.Operations, live.ProductId, live.VariantId, null));
        Assert.True(await VariantExistsAsync(live.VariantId));
        Assert.Null(await AuditAsync(CatalogService.VariantDeletedAuditAction, live.VariantId));

        var draft = await SeedProductAsync("var-draft", 10m, ProductStatus.Draft, secondVariant: true);
        Assert.Equal((HttpStatusCode.OK, null), await PatchAsync(MembershipRole.Operations, draft.ProductId, draft.VariantId, "DRAFT"));
        Assert.False(await VariantExistsAsync(draft.VariantId));
        Assert.Equal(await UserIdAsync(MembershipRole.Operations), (await AuditAsync(CatalogService.VariantDeletedAuditAction, draft.VariantId))!.ActorUserId);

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
            var audit = (await AuditAsync(CatalogService.VariantDeletedAuditAction, card.VariantId))!;
            Assert.Equal(await UserIdAsync(role), audit.ActorUserId);
            Assert.Equal("ProductVariant", audit.TargetType);
        }
    }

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
                // The list's variant shape never carried the cost (CatalogService.ListVariantShape), for any role.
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

    // B14B-I04. Before: any working role marked a shared notice read (or dismissed it) for everyone.
    [PostgreSqlFact]
    public async Task Only_the_owner_and_administrators_mark_a_shared_notice_for_everyone()
    {
        var key = $"job-alert:yetki-{Guid.NewGuid():N}";
        await using (var scope = fixture.Host!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = DateTimeOffset.UtcNow;
            db.PanelNotifications.Add(new PanelNotification { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, UserId = null, ClientKey = key, Severity = "ERROR", Category = "ATTENTION", Title = "İş Başarısız", Message = "Bir iş art arda başarısız oldu.", CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync();
        }

        async Task<(DateTimeOffset? ReadAt, DateTimeOffset? DismissedAt)> StateAsync()
        {
            await using var scope = fixture.Host!.Services.CreateAsyncScope();
            var row = await scope.ServiceProvider.GetRequiredService<AppDbContext>().PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == fixture.TenantId && x.ClientKey == key);
            return (row.ReadAt, row.DismissedAt);
        }

        foreach (var role in new[] { MembershipRole.Operations, MembershipRole.Accounting })
        {
            var (client, csrf, signIn) = await fixture.SignInAsync(role, ownNetwork: true);
            using (client)
            using (signIn)
            {
                foreach (var (path, body) in new (string, object)[] { ("/api/v1/notifications/read", new { all = true }), ("/api/v1/notifications/read", new { clientKeys = new[] { key } }), ("/api/v1/notifications/dismiss", new { clientKeys = new[] { key } }) })
                {
                    using var answered = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, path, csrf, body));
                    Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
                }
                // The notice is still in the list the role reads, unread.
                using var list = await client.GetAsync("/api/v1/notifications?state=UNREAD");
                Assert.Contains((await list.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items").EnumerateArray(), item => item.GetProperty("clientKey").GetString() == key);
            }
            Assert.Equal((null, null), await StateAsync());
        }
        var (reader, readerCsrf, readerSignIn) = await fixture.SignInAsync(MembershipRole.ReadOnly, ownNetwork: true);
        using (reader)
        using (readerSignIn)
        using (var refused = await reader.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/notifications/read", readerCsrf, new { all = true })))
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal((null, null), await StateAsync());

        var (owner, ownerCsrf, ownerSignIn) = await fixture.SignInAsync(MembershipRole.Owner, ownNetwork: true);
        using (owner)
        using (ownerSignIn)
        {
            using (var read = await owner.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/notifications/read", ownerCsrf, new { clientKeys = new[] { key } })))
                Assert.Equal(1, (await read.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("updated").GetInt32());
            using (var dismissed = await owner.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/notifications/dismiss", ownerCsrf, new { clientKeys = new[] { key } })))
                Assert.Equal(1, (await dismissed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("updated").GetInt32());
        }
        var state = await StateAsync();
        Assert.NotNull(state.ReadAt);
        Assert.NotNull(state.DismissedAt);

        // An administrator sets them too.
        await using (var scope = fixture.Host!.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().PanelNotifications.Where(x => x.TenantId == fixture.TenantId && x.ClientKey == key)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.ReadAt, (DateTimeOffset?)null));
        var (admin, adminCsrf, adminSignIn) = await fixture.SignInAsync(MembershipRole.Administrator, ownNetwork: true);
        using (admin)
        using (adminSignIn)
        using (var read = await admin.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/notifications/read", adminCsrf, new { all = true })))
            Assert.True((await read.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("updated").GetInt32() >= 1);
        Assert.NotNull((await StateAsync()).ReadAt);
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
