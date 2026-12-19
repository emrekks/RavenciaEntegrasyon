using MarketplaceHub.Api.Common;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Catalog;

// The cost writes of one Kaydet of the products page's Toplu Düzenleme window (its Maliyet value), in one request like the
// price writes (POST /variants/price-writes). Each write runs as its own scope and save at the version the window loaded, in
// the order given, and answers with its own status and message. Cost is the panel's own figure: nothing is queued for a
// marketplace.
public sealed record QuickEditCostWritesCommand(IReadOnlyList<QuickEditVariantCostWrite> Writes);
public sealed record QuickEditVariantCostWrite(Guid VariantId, long ExpectedVersion, decimal CostPrice);
public sealed record QuickEditCostWritesView(IReadOnlyList<QuickEditWriteResult> Writes);

public static class QuickEditCostWriteEndpoints
{
    internal const int MaxQuickEditCostWrites = 500;

    internal static void Map(RouteGroupBuilder api) =>
        api.MapPost("/variants/cost-writes", async (QuickEditCostWritesCommand command, HttpContext http, IServiceScopeFactory scopes, ILoggerFactory loggers) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            if (RequireIdempotency(http) is { } keyFailure) return keyFailure;
            var writes = command.Writes ?? [];
            if (writes.Count == 0) return ApiProblems.Of(http, "VALIDATION_FAILED", "Kaydedilecek maliyet yok.", 422);
            if (writes.Any(write => write is null || write.VariantId == Guid.Empty))
                return ApiProblems.Of(http, "INVALID_REQUEST_BODY", "Maliyetlerden biri eksik ya da okunamadı; sayfayı yenileyip yeniden deneyin.", 400);
            if (writes.Count > MaxQuickEditCostWrites)
                return ApiProblems.Of(http, "VALIDATION_FAILED", $"Tek seferde en fazla {MaxQuickEditCostWrites} maliyet kaydedilebilir.", 422);
            var logger = loggers.CreateLogger("MarketplaceHub.Api.Catalog.QuickEditCostWrites");
            var results = new List<QuickEditWriteResult>(writes.Count);
            foreach (var write in writes)
                results.Add(await CatalogEndpoints.RunQuickEditWriteAsync(scopes, logger, write.VariantId, write.ExpectedVersion, async services =>
                {
                    var result = await services.GetRequiredService<IVariantCostService>().UpdateVariantCostAsync(tenant.TenantId, tenant.UserId, write.VariantId, write.ExpectedVersion,
                        new UpdateVariantCostCommand(write.CostPrice), http.TraceIdentifier, http.RequestAborted);
                    return (result.Error, result.Value?.Version);
                }, http.RequestAborted));
            return Results.Ok(new QuickEditCostWritesView(results));
        }).Produces<QuickEditCostWritesView>().RequireIdempotencyKey();
}
