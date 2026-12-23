using MarketplaceHub.Api.Catalog;
using MarketplaceHub.Api.Common;
using MarketplaceHub.Api.Operations;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Api.Marketplace;

public static class QuestionEndpoints
{
    // Every marketplace whose questions the panel reads; "Yenile" queues all of them.
    internal static readonly string[] QuestionPlatforms = PlatformProfile.QuestionPlatformCodes;

    public static IEndpointRouteBuilder MapQuestionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1").WithGates(ApiGate.SignedIn, ApiGate.Operations);
        // Unified paging (PagingContract): after, the nextCursor of the previous page, wins over page. The cursor is given
        // where the order is total: newest and oldest first (ties by id), not UPDATED (ties by the creation time only).
        api.MapGet("/questions",
            async (HttpContext http, IMarketplaceQuestionService service, string? kind, string? status, string? platform, Guid? connectionId,
                DateTimeOffset? dateFrom, DateTimeOffset? dateTo, string? search, int? page, int? limit, string? sort, string? after, int? pageSize,
                string? platforms) =>
        {
            var tenant = http.RequestServices.GetRequiredService<ITenantContextAccessor>().Current;
            if (tenant is null) return MarketplaceHub.Api.Security.ApiProblems.Unauthenticated(http);
            var order = sort ?? "NEWEST";
            var orderIsTotal = !order.Trim().Equals("UPDATED", StringComparison.OrdinalIgnoreCase);
            OffsetCursor.RefuseWhereOrderIsNotTotal(after, orderIsTotal);
            // The service brings limit into 1-100; the cursor is cut for that size.
            // NumberedPage: page with pageSize (limit, its older name, still read); the cursor pages by limit.
            var size = string.IsNullOrWhiteSpace(after) ? pageSize ?? limit ?? 50 : limit ?? 50;
            var cursorPage = OffsetCursor.PageIndex(after, Math.Clamp(size, 1, 100));
            var result = await service.ListAsync(tenant.TenantId,
                new(kind ?? "ALL", status, EndpointHelpers.SinglePlatform(platforms, platform), connectionId, dateFrom, dateTo, search,
                    cursorPage is { } index ? index + 1 : page ?? 1, size, order),
                http.RequestAborted);
            var hasMore = (long)result.Page * result.Limit < result.TotalCount;
            return Results.Ok(MarketplaceHub.Api.Security.PersonalDataVisibility.ForRole(result, tenant.Role) with
            {
                PageSize = result.Limit,
                HasMore = hasMore,
                NextCursor = orderIsTotal ? OffsetCursor.Next(result.Page - 1, result.Limit, result.TotalCount) : null
            });
        }).Produces<MarketplaceQuestionListPage>();
        api.MapGet("/questions/{id:guid}", async (Guid id, HttpContext http, IMarketplaceQuestionService service) =>
        {
            var tenant = http.RequestServices.GetRequiredService<ITenantContextAccessor>().Current;
            if (tenant is null) return MarketplaceHub.Api.Security.ApiProblems.Unauthenticated(http);
            var question = MarketplaceHub.Api.Security.PersonalDataVisibility.ForRole(await service.GetAsync(tenant.TenantId, id, http.RequestAborted), tenant.Role);
            return question is null ? MarketplaceHub.Api.Security.ApiProblems.NotFound(http, "Soru bulunamadı.") : Results.Ok(question);
        }).Produces<MarketplaceQuestionView>();
        api.MapGet("/questions/{id:guid}/customer-history", async (Guid id, HttpContext http, IMarketplaceQuestionService service) =>
        {
            var tenant = http.RequestServices.GetRequiredService<ITenantContextAccessor>().Current;
            if (tenant is null) return MarketplaceHub.Api.Security.ApiProblems.Unauthenticated(http);
            var history = MarketplaceHub.Api.Security.PersonalDataVisibility.ForRole(await service.CustomerHistoryAsync(tenant.TenantId, id, http.RequestAborted), tenant.Role);
            return history is null ? MarketplaceHub.Api.Security.ApiProblems.NotFound(http, "Soru bulunamadı.") : Results.Ok(history);
        }).Produces<IReadOnlyList<MarketplaceQuestionView>>();
        api.MapPost("/questions/sync", async (QuestionSyncRequest request, HttpContext http, IMarketplaceQuestionService service) =>
        {
            var tenant = http.RequestServices.GetRequiredService<ITenantContextAccessor>().Current;
            if (tenant is null) return MarketplaceHub.Api.Security.ApiProblems.Unauthenticated(http);
            if (!HasIdempotencyKey(http)) return MarketplaceHub.Api.Security.ApiProblems.Of(http, "IDEMPOTENCY_KEY_REQUIRED", RefusedKeyMessage(http), 400);
            if (!string.IsNullOrWhiteSpace(request.PlatformCode) && !QuestionPlatforms.Contains(request.PlatformCode))
                return MarketplaceHub.Api.Security.ApiProblems.Of(http, "QUESTION_SYNC_PLATFORM_INVALID", "Soru çekimi için desteklenen platformu seçin.", 400);
            var lookups = http.RequestServices.GetRequiredService<MarketplaceLookupQueryService>();
            var sales = http.RequestServices.GetRequiredService<IMarketplaceSalesService>();
            var connections = await lookups.QuestionSyncConnectionIdsAsync(tenant.TenantId, QuestionPlatforms, request.PlatformCode, http.RequestAborted);
            var jobs = new List<Guid>();
            ServiceError? firstError = null;
            // One store that cannot read questions right now does not keep the others from refreshing.
            foreach (var connectionId in connections)
            {
                var queued = await sales.EnqueueQuestionSyncAsync(tenant.TenantId, connectionId, request.Kind, http.TraceIdentifier, http.RequestAborted);
                if (queued.Succeeded) jobs.Add(queued.Value);
                else firstError ??= queued.Error;
            }
            if (jobs.Count == 0 && firstError is not null) return MarketplaceHub.Api.Security.ApiProblems.Of(http, firstError);
            return Results.Accepted(value: new { jobs, queuedConnections = jobs.Count, skippedConnections = connections.Count - jobs.Count });
        }).RequireIdempotencyKey().Produces<QuestionSyncQueuedView>(StatusCodes.Status202Accepted);
        api.MapGet("/questions/sync-state", async (HttpContext http, IMarketplaceQuestionService service) =>
        {
            var tenant = http.RequestServices.GetRequiredService<ITenantContextAccessor>().Current;
            return tenant is null ? MarketplaceHub.Api.Security.ApiProblems.Unauthenticated(http) : Results.Ok(await service.SyncStatesAsync(tenant.TenantId, http.RequestAborted));
        }).Produces<IReadOnlyList<MarketplaceQuestionSyncStateView>>();
        api.MapPost("/questions/{id:guid}/answer", async (Guid id, AnswerQuestionCommand command, HttpContext http, IMarketplaceQuestionService service) =>
        {
            var tenant = http.RequestServices.GetRequiredService<ITenantContextAccessor>().Current;
            if (tenant is null) return MarketplaceHub.Api.Security.ApiProblems.Unauthenticated(http);
            if (!ApiIdempotencyHeaderPolicy.TryGetKey(http.Request.Headers, out var key, out var conflictingKeys))
                return MarketplaceHub.Api.Security.ApiProblems.Of(http, conflictingKeys ? "IDEMPOTENCY_KEY_CONFLICT" : "IDEMPOTENCY_KEY_REQUIRED",
                    conflictingKeys ? "İstekte birbirinden farklı iki işlem anahtarı var; sayfayı yenileyip yeniden deneyin." : "İstek işlem anahtarı olmadan geldi; sayfayı yenileyip yeniden deneyin.", 400);
            var result = await service.AnswerAsync(tenant.TenantId, tenant.UserId, id, command.Version, command.Text ?? "", key, http.TraceIdentifier, http.RequestAborted);
            // The answer is sent to the marketplace live; its status is mapped to the panel's.
            if (!result.Succeeded) return MarketplaceHub.Api.Security.ApiProblems.Of(http, MarketplaceErrorStatus.ForPanel(result.Error!));
            http.Response.Headers.ETag = $"\"v{result.Value!.Version}\"";
            return Results.Ok(result.Value);
        }).WithServerBudget().RequireIdempotencyKey().Produces<MarketplaceQuestionView>();
        // What reporting a question means on a marketplace: whether it is possible, the reasons, the states that allow it.
        api.MapGet("/questions/report-reasons", (HttpContext http, IMarketplaceQuestionService service, string? platform) =>
        {
            var tenant = http.RequestServices.GetRequiredService<ITenantContextAccessor>().Current;
            if (tenant is null) return MarketplaceHub.Api.Security.ApiProblems.Unauthenticated(http);
            if (string.IsNullOrWhiteSpace(platform) || !QuestionPlatforms.Contains(platform.Trim().ToUpperInvariant()))
                return MarketplaceHub.Api.Security.ApiProblems.Of(http, "QUESTION_REPORT_PLATFORM_INVALID", "Soru bildirme kuralları için desteklenen platformu seçin.", 400);
            return Results.Ok(service.ReportCapability(platform.Trim().ToUpperInvariant()));
        }).Produces<QuestionReportCapability>();
        api.MapPost("/questions/{id:guid}/report", async (Guid id, ReportQuestionCommand command, HttpContext http, IMarketplaceQuestionService service) =>
        {
            var tenant = http.RequestServices.GetRequiredService<ITenantContextAccessor>().Current;
            if (tenant is null) return MarketplaceHub.Api.Security.ApiProblems.Unauthenticated(http);
            if (!ApiIdempotencyHeaderPolicy.TryGetKey(http.Request.Headers, out var key, out var conflictingKeys) || string.IsNullOrWhiteSpace(key) || key.Length > 200)
                return MarketplaceHub.Api.Security.ApiProblems.Of(http, conflictingKeys ? "IDEMPOTENCY_KEY_CONFLICT" : "IDEMPOTENCY_KEY_REQUIRED",
                    conflictingKeys ? "İstekte birbirinden farklı iki işlem anahtarı var; sayfayı yenileyip yeniden deneyin." : RefusedKeyMessage(http), 400);
            var result = await service.ReportAsync(tenant.TenantId, tenant.UserId, id, command, key, http.TraceIdentifier, http.RequestAborted);
            if (!result.Succeeded) return MarketplaceHub.Api.Security.ApiProblems.Of(http, MarketplaceErrorStatus.ForPanel(result.Error!));
            http.Response.Headers.ETag = $"\"v{result.Value!.Version}\"";
            return Results.Ok(result.Value);
        }).WithServerBudget().RequireIdempotencyKey().Produces<MarketplaceQuestionView>();
        api.MapGet("/question-templates", async (HttpContext http, IMarketplaceQuestionService service) =>
        {
            var tenant = http.RequestServices.GetRequiredService<ITenantContextAccessor>().Current;
            return tenant is null ? MarketplaceHub.Api.Security.ApiProblems.Unauthenticated(http) : Results.Ok(await service.TemplatesAsync(tenant.TenantId, http.RequestAborted));
        }).Produces<IReadOnlyList<MarketplaceQuestionTemplateView>>();
        api.MapPost("/question-templates", async (SaveQuestionTemplateCommand command, HttpContext http, IMarketplaceQuestionService service) =>
        {
            var tenant = http.RequestServices.GetRequiredService<ITenantContextAccessor>().Current;
            if (tenant is null) return MarketplaceHub.Api.Security.ApiProblems.Unauthenticated(http);
            // Each call creates a template: the key makes a repeat replay the first answer instead of a duplicate.
            if (EndpointHelpers.RequireIdempotency(http) is { } missingKey) return missingKey;
            var result = await service.SaveTemplateAsync(tenant.TenantId, null, null, command, http.RequestAborted);
            return result.Succeeded ? Results.Created($"/api/v1/question-templates/{result.Value!.Id:D}", result.Value) : MarketplaceHub.Api.Security.ApiProblems.Of(http, result.Error!);
        }).Produces<MarketplaceQuestionTemplateView>(StatusCodes.Status201Created).RequireIdempotencyKey();
        api.MapPut("/question-templates/{id:guid}", async (Guid id, SaveQuestionTemplateCommand command, HttpContext http, IMarketplaceQuestionService service) =>
        {
            var tenant = http.RequestServices.GetRequiredService<ITenantContextAccessor>().Current;
            if (tenant is null) return MarketplaceHub.Api.Security.ApiProblems.Unauthenticated(http);
            if (!TryVersion(http.Request.Headers.IfMatch, out var version)) return MarketplaceHub.Api.Security.ApiProblems.Of(http, "IF_MATCH_REQUIRED", "Güncelleme için kaydın geçerli sürümü gerekir; sayfayı yenileyip yeniden deneyin.", 400);
            var result = await service.SaveTemplateAsync(tenant.TenantId, id, version, command, http.RequestAborted);
            if (!result.Succeeded) return MarketplaceHub.Api.Security.ApiProblems.Of(http, result.Error!);
            http.Response.Headers.ETag = $"\"v{result.Value!.Version}\"";
            return Results.Ok(result.Value);
        }).Produces<MarketplaceQuestionTemplateView>().IfMatch().Idempotent(WriteReasons.VersionGuarded);
        api.MapDelete("/question-templates/{id:guid}", async (Guid id, HttpContext http, IMarketplaceQuestionService service) =>
        {
            var tenant = http.RequestServices.GetRequiredService<ITenantContextAccessor>().Current;
            if (tenant is null) return MarketplaceHub.Api.Security.ApiProblems.Unauthenticated(http);
            if (!TryVersion(http.Request.Headers.IfMatch, out var version)) return MarketplaceHub.Api.Security.ApiProblems.Of(http, "IF_MATCH_REQUIRED", "Silme için kaydın geçerli sürümü gerekir; sayfayı yenileyip yeniden deneyin.", 400);
            var result = await service.DeleteTemplateAsync(tenant.TenantId, id, version, http.RequestAborted);
            return result.Succeeded ? Results.NoContent() : MarketplaceHub.Api.Security.ApiProblems.Of(http, result.Error!);
        }).Produces(StatusCodes.Status204NoContent).IfMatch().Idempotent(WriteReasons.VersionGuarded);
        return endpoints;
    }

    // Any non-empty key: the panel prefixes its keys with a scope ("question-sync:{uuid}"), which a GUID-only check refused
    // as a missing key (20 Oct 2026, the questions page's Yenile button).
    private static bool HasIdempotencyKey(HttpContext http) => ApiIdempotencyHeaderPolicy.TryGetKey(http.Request.Headers, out var key, out _) && !string.IsNullOrWhiteSpace(key) && key.Length <= 200;

    // A key that was sent but is too long, or sent twice with two values, is told so, not that it is missing.
    internal static string RefusedKeyMessage(HttpContext http) => ApiIdempotencyHeaderPolicy.TryGetKey(http.Request.Headers, out var key, out var conflictingKeys)
        ? key.Length > 200
            ? "İstekteki işlem anahtarı çok uzun (en fazla 200 karakter); sayfayı yenileyip yeniden deneyin."
            : "İstek işlem anahtarı olmadan geldi; sayfayı yenileyip yeniden deneyin."
        : conflictingKeys
            ? "İstekte birbirinden farklı iki işlem anahtarı var; sayfayı yenileyip yeniden deneyin."
            : "İstek işlem anahtarı olmadan geldi; sayfayı yenileyip yeniden deneyin.";

    private static bool TryVersion(string? value, out long version)
    {
        version = 0;
        return value is { Length: >= 4 }
            && value.StartsWith("\"v", StringComparison.Ordinal)
            && value.EndsWith('"')
            && long.TryParse(value[2..^1], out version)
            && version > 0;
    }
    public sealed record QuestionSyncRequest(string? Kind, string? PlatformCode = null);
}
