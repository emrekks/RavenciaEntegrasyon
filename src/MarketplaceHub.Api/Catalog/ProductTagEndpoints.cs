using MarketplaceHub.Api.Common;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Catalog;

// Ürün etiketleri (15 Dec 2026): the tenant's tags and their assignment to products (a card stands for its model, the row of
// the products list). The gates are the product list's: every signed-in role reads, the catalogue roles (Operations) write.
// The products list filters by tag itself (GET /products?tags=&tagMatch=). Rename, merge and delete write an audit row with
// the caller and the request's trace id.
public static class ProductTagEndpoints
{
    public static RouteGroupBuilder MapProductTagEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/catalog/product-tags", async (HttpContext http, ProductTagService tags) =>
            Tenant(http) is { } tenant ? Results.Ok(await tags.ListAsync(tenant.TenantId, http.RequestAborted)) : Unauthorized(http)).Produces<ProductTagListView>();
        api.MapPost("/catalog/product-tags", async (SaveProductTagCommand command, HttpContext http, ProductTagService tags) =>
            Tenant(http) is { } tenant && RequireIdempotency(http) is null ? Created(await tags.CreateAsync(tenant.TenantId, command, http.RequestAborted), "/api/v1/catalog/product-tags") : MissingContext(http))
            .RequireIdempotencyKey().Produces<ProductTagView>(StatusCodes.Status201Created);
        api.MapPatch("/catalog/product-tags/{id:guid}", async (Guid id, SaveProductTagCommand command, HttpContext http, ProductTagService tags) =>
            Tenant(http) is { } tenant ? Result(await tags.RenameAsync(tenant.TenantId, id, command, http.RequestAborted, tenant.UserId, http.TraceIdentifier), Results.Ok) : Unauthorized(http))
            .Produces<ProductTagView>().Idempotent(WriteReasons.Replaces);
        api.MapDelete("/catalog/product-tags/{id:guid}", async (Guid id, HttpContext http, ProductTagService tags) =>
            Tenant(http) is { } tenant ? Result(await tags.DeleteAsync(tenant.TenantId, id, http.RequestAborted, tenant.UserId, http.TraceIdentifier), Results.Ok) : Unauthorized(http))
            .Produces<ProductTagDeletedView>().Idempotent(WriteReasons.Removes);
        // Birleştir: the tag of the path goes into IntoTagId (one transaction); the group's write gate, as an assignment's.
        api.MapPost("/catalog/product-tags/{id:guid}/merge", async (Guid id, ProductTagMergeCommand command, HttpContext http, ProductTagService tags) =>
            Tenant(http) is { } tenant && RequireIdempotency(http) is null ? Result(await tags.MergeAsync(tenant.TenantId, id, command, http.RequestAborted, tenant.UserId, http.TraceIdentifier), Results.Ok) : MissingContext(http))
            .RequireIdempotencyKey().Produces<ProductTagMergeResult>();
        // Adds and removes tags on the models of up to 2.000 cards in one request (one transaction, set-based).
        api.MapPost("/catalog/product-tags/assignments", async (ProductTagAssignmentCommand command, HttpContext http, ProductTagService tags) =>
            Tenant(http) is { } tenant && RequireIdempotency(http) is null ? Result(await tags.AssignAsync(tenant.TenantId, command, http.RequestAborted), Results.Ok) : MissingContext(http))
            .RequireIdempotencyKey().Produces<ProductTagAssignmentResult>();
        return api;
    }
}
