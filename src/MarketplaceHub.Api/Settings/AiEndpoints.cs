using MarketplaceHub.Api.Common;
using MarketplaceHub.Infrastructure.Ai;
using MarketplaceHub.Infrastructure.SizeCharts;
using Microsoft.EntityFrameworkCore;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Settings;

// Ayarlar › Yapay Zekâ (owner and administrator only; RoleAuthorizationMiddleware) and its first consumer, the
// product editor's size chart. Both serve the installation's own workspace alone (RequireHostWorkspace): the design is its shop's.
//   GET  /api/v1/settings/ai                       key saved or not (never the key), default model, skills
//   PUT  /api/v1/settings/ai                       save; a blank apiKey keeps the saved one; audit-logged
//   POST /api/v1/settings/ai/test                  a tiny request with the saved key and model
//   POST /api/v1/settings/ai/skills/{key}/upload   multipart "file": the owner's .skill / .zip file; without a file:
//                                                  the copy bundled with the panel. Either goes to the Skills API.
//   GET  /api/v1/settings/ai/usage                 the latest Claude calls (who, what, tokens, cost)
//   GET  /api/v1/products/{id}/size-chart          sizes, last measurements, the chart picture, AI readiness
//   POST /api/v1/products/{id}/size-chart/generate draws the chart (Claude + beden-tablosu skill); 30-180 s
//   PUT  /api/v1/products/{id}/size-chart          which picture of the card is its size chart (editor's Kaydet)
public static class AiEndpoints
{
    public sealed record SaveRequest(string? ApiKey, string? DefaultModel);
    public sealed record SizeChartMarkRequest(string? Url);

    public static IEndpointRouteBuilder MapAiEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var settings = endpoints.MapGroup("/api/v1/settings/ai").WithGates(ApiGate.Elevated, ApiGate.Elevated).RequireHostWorkspace();
        settings.MapGet("", GetAsync).Produces<AiSettingsView>();
        settings.MapPut("", SaveAsync).Idempotent("replaces the stored AI settings; If-Match refuses a stale repeat").Produces<AiSettingsView>().IfMatch(required: false);
        settings.MapPost("/test", TestAsync).NotIdempotent("each call makes a small paid request to Claude and records its usage").Produces<AiConnectionTestView>();
        settings.MapPost("/skills/{key}/upload", UploadSkillAsync).DisableAntiforgery().NotIdempotent("uploads the skill file to Anthropic as a new skill version each time").Produces<AiSettingsView>();
        settings.MapGet("/usage", UsageAsync).Produces<AiUsageView>();

        var products = endpoints.MapGroup("/api/v1/products/{id:guid}/size-chart").WithGates(ApiGate.SignedIn, ApiGate.Operations);
        products.MapGet("", GetSizeChartAsync).Produces<SizeChartView>();
        // Each call is a paid Claude generation that stores a new picture, so a repeat must not run again: the key makes a
        // repeat replay the first answer (IdempotencyMiddleware), and one still running answers IDEMPOTENCY_IN_PROGRESS.
        products.MapPost("/generate", GenerateSizeChartAsync).RequireHostWorkspace().RequireIdempotencyKey().Produces<SizeChartGenerated>();
        products.MapPut("", MarkSizeChartAsync).Idempotent("sets the card's size chart to the address the body names").Produces<SizeChartMarkedView>();
        return endpoints;
    }

    private static async Task<IResult> GetAsync(HttpContext http, AiSettingsService service)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        return Versioned(http, await service.GetAsync(tenant.TenantId, http.RequestAborted));
    }

    private static async Task<IResult> SaveAsync(SaveRequest request, HttpContext http, AiSettingsService service)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        if (IfMatchVersion(http, out var expected) is { } invalidEtag) return invalidEtag;
        // D9: a stored setting is changed only over the version the page read (If-Match), never blind.
        if (expected is null && (await service.GetAsync(tenant.TenantId, http.RequestAborted)).Version > 0) return SettingsEndpoints.PreconditionRequired(http);
        try
        {
            var result = await service.SaveAsync(tenant.TenantId, tenant.UserId, http.TraceIdentifier, request.ApiKey, request.DefaultModel, expected, http.RequestAborted);
            return result.Settings is { } saved
                ? Versioned(http, saved)
                : Problem(http, new("AI_SETTINGS_INVALID", result.Error ?? "Yapay zekâ ayarları geçersiz.", 400));
        }
        catch (DbUpdateException exception) when (exception is DbUpdateConcurrencyException || SettingsEndpoints.IsUniqueViolation(exception))
        {
            return Problem(http, new("PRECONDITION_FAILED", "Ayarlar başka bir oturumda değişti; sayfayı yenileyip yeniden deneyin.", 412));
        }
    }

    private static async Task<IResult> TestAsync(HttpContext http, ClaudeService claude)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        try
        {
            var model = await claude.TestAsync(new AiCallContext(tenant.TenantId, tenant.UserId, "CONNECTION_TEST"), http.RequestAborted);
            return Results.Ok(new { ok = true, model, message = $"Bağlantı çalışıyor: {model} yanıt verdi." });
        }
        catch (ClaudeException exception) { return Problem(http, new(exception.Code, exception.Message, exception.Status)); }
    }

    private static async Task<IResult> UploadSkillAsync(string key, HttpContext http, ClaudeService claude)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        if (AiSkillCatalog.Find(key) is not { } skill) return Problem(http, new("AI_SKILL_UNKNOWN", "Bu adla bir beceri yok.", 404));
        var bundle = new AiSkillBundle(skill.Name, skill.Files, skill.BundleHash);
        var source = AiUploadedSkillView.Bundled;
        string? fileName = null;
        if (http.Request.HasFormContentType)
        {
            var sizeFeature = http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
            if (sizeFeature is { IsReadOnly: false }) sizeFeature.MaxRequestBodySize = AiSkillPackage.MaxUploadBytes + 128 * 1024;
            var form = await http.Request.ReadFormAsync(http.RequestAborted);
            if (form.Files.GetFile("file") is not { } file) return Problem(http, new("VALIDATION_FAILED", "Beceri dosyası (file) gönderilmedi.", 422));
            fileName = Path.GetFileName(file.FileName.Replace('\\', '/'));
            if (fileName.Length is 0 or > 120 || !(fileName.EndsWith(".skill", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
                return Problem(http, new("AI_SKILL_FILE_INVALID", "Yalnız .skill ya da .zip uzantılı beceri dosyası yüklenebilir.", 422));
            if (file.Length is <= 0 or > AiSkillPackage.MaxUploadBytes)
                return Problem(http, new("AI_SKILL_FILE_INVALID", $"Beceri dosyası boş olamaz ve en fazla {AiSkillPackage.MaxUploadBytes / 1024 / 1024} MB olabilir.", 422));
            await using var input = file.OpenReadStream();
            using var buffer = new MemoryStream();
            await input.CopyToAsync(buffer, http.RequestAborted);
            buffer.Position = 0;
            var (read, error) = AiSkillPackage.Read(buffer);
            if (read is null) return Problem(http, new("AI_SKILL_FILE_INVALID", error ?? "Beceri dosyası okunamadı.", 422));
            (bundle, source) = (read, AiUploadedSkillView.File);
        }
        try
        {
            var context = new AiCallContext(tenant.TenantId, tenant.UserId, "SKILL_UPLOAD", "Skill", null, fileName is null ? skill.Title : $"{skill.Title} ({fileName})");
            var view = await claude.UploadSkillAsync(context, http.TraceIdentifier, skill, bundle, source, fileName, http.RequestAborted);
            return Versioned(http, view);
        }
        catch (ClaudeException exception) { return Problem(http, new(exception.Code, exception.Message, exception.Status)); }
    }

    private static async Task<IResult> UsageAsync(HttpContext http, ClaudeService claude, int? limit)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        var items = await claude.RecentAsync(tenant.TenantId, limit ?? 50, http.RequestAborted);
        return Results.Ok(new { items });
    }

    private static async Task<IResult> GetSizeChartAsync(Guid id, HttpContext http, SizeChartService service)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        var view = await service.GetAsync(tenant.TenantId, id, http.RequestAborted);
        return view is null ? Problem(http, new("RESOURCE_NOT_FOUND", "Ürün bulunamadı.", 404)) : Results.Ok(view);
    }

    private static async Task<IResult> GenerateSizeChartAsync(Guid id, SizeChartInput request, HttpContext http, SizeChartService service, AiRunGate gate)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        if (RequireIdempotency(http) is { } missingKey) return missingKey;
        // API-GUVENLIK-3: a second press, tab or user does not start another billed run for the same card, and a tenant
        // runs at most AiRunGate.PerTenant charts at once.
        using var lease = gate.TryEnter(tenant.TenantId, $"size-chart:{id:N}", out var refusal);
        if (lease is null)
            return refusal == AiRunGate.Refusal.SubjectBusy
                ? Problem(http, new("SIZE_CHART_BUSY", "Bu ürün için beden tablosu zaten hazırlanıyor; bitmesini bekleyin.", 409))
                : Problem(http, new("AI_BUSY", $"Aynı anda en fazla {AiRunGate.PerTenant} beden tablosu hazırlanabilir; biri bitince tekrar deneyin.", 429));
        // Vazgeç closes the request: the paid drawing stops with it (D4), although a keyed write otherwise outlives its client.
        try { return Results.Ok(await service.GenerateAsync(tenant.TenantId, tenant.UserId, id, request, Catalog.IdempotencyMiddleware.ClientAborted(http))); }
        catch (SizeChartException exception) { return Problem(http, new(exception.Code, exception.Message, exception.Status)); }
    }

    private static async Task<IResult> MarkSizeChartAsync(Guid id, SizeChartMarkRequest request, HttpContext http, SizeChartService service)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        try { return Results.Ok(new { sizeChartUrl = await service.SetAsync(tenant.TenantId, tenant.UserId, id, request.Url, http.RequestAborted) }); }
        catch (SizeChartException exception) { return Problem(http, new(exception.Code, exception.Message, exception.Status)); }
    }

    private static IResult Versioned(HttpContext http, AiSettingsView view)
    {
        if (view.Version > 0) http.Response.Headers.ETag = $"\"v{view.Version}\"";
        return Results.Ok(view);
    }

}
