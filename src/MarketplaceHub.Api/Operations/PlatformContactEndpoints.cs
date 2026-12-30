using MarketplaceHub.Api.Common;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Operations;

// How whoever runs the installation is reached (PlatformContact).
//   GET /api/v1/platform/contact   the text and its version, for Admin Paneli
//   PUT /api/v1/platform/contact   writes it over the version that was read (If-Match; without one: none was written yet); empty takes it away
//   GET /api/v1/auth/contact       the text alone, for anybody: the sign-in screen shows it before there is a session
public static class PlatformContactEndpoints
{
    public sealed record ContactRequest(string? Text);
    public sealed record PublicContactView(string? Text);

    public static IEndpointRouteBuilder MapPlatformContactEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/platform/contact").WithGates(ApiGate.Platform, ApiGate.Platform);
        group.MapGet("", async (PlatformContact contact, HttpContext http) => Results.Ok(await contact.GetAsync(http.RequestAborted))).Produces<PlatformContactView>();
        group.MapPut("", SaveAsync).IfMatch(required: false).Idempotent(WriteReasons.VersionGuarded).Produces(StatusCodes.Status204NoContent);
        endpoints.MapGroup("/api/v1/auth").WithGates(ApiGate.Open, ApiGate.Open)
            .MapGet("/contact", async (PlatformContact contact, HttpContext http) => Results.Ok(new PublicContactView((await contact.GetAsync(http.RequestAborted)).Text))).Produces<PublicContactView>();
        return endpoints;
    }

    private static async Task<IResult> SaveAsync(ContactRequest request, PlatformContact contact, HttpContext http)
    {
        if (http.Items["UserSession"] is not UserSession session) return ApiProblems.Unauthenticated(http);
        if (IfMatchVersion(http, out var read) is { } invalid) return invalid;
        var text = TypedName.Clean(request.Text);
        if (text.Length > PlatformContact.MaxLength) return ApiProblems.Of(null, "INVALID_REQUEST", $"İletişim bilgisi en çok {PlatformContact.MaxLength} karakter olabilir.", 400);
        return await contact.SaveAsync(text, read ?? 0, session.UserId, http.TraceIdentifier, http.RequestAborted) switch
        {
            PlatformContactOutcome.Done => Results.NoContent(),
            PlatformContactOutcome.Stale => ApiProblems.Of(null, "PLATFORM_CONTACT_STALE", "İletişim bilgisi başka bir oturumda değişti; sayfayı yenileyip yeniden deneyin.", 412),
            _ => ApiProblems.Of(null, "PLATFORM_CONTACT_NO_WORKSPACE", "Kurulumun kendi çalışma alanı kayıtlı değil; iletişim bilgisi saklanamıyor.", 409)
        };
    }
}
