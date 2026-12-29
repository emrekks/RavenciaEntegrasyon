using MarketplaceHub.Domain;

namespace MarketplaceHub.Api.Security;

/// <summary>
/// The tabs of one browser share the session cookie. A tab left open as one person went on reading and writing in the workspace of whoever
/// signed in next in another tab. The panel therefore names the account its screen shows (tenant and user, client.ts screenAccountHeader)
/// and a session of anyone else is refused before anything is read or written. A request without the header (a link, an image, a
/// monitor, the sign-in) belongs to no screen and goes by its session alone.
/// </summary>
public static class ScreenAccount
{
    public const string HeaderName = "X-Screen-Account";
    public const string RefusalCode = "SESSION_OF_ANOTHER_ACCOUNT";
    public const string Refusal = "Bu tarayıcıda başka bir hesapla ya da firmayla giriş yapıldı; sayfayı yenileyin.";

    public static bool Matches(HttpRequest request, UserSession session) =>
        !request.Headers.TryGetValue(HeaderName, out var named)
        || named.ToString().Split(':') is [var tenant, var user] && IsSame(user, session.UserId) && (tenant.Length == 0 || session.TenantId is null || IsSame(tenant, session.TenantId.Value));

    // A screen at a sign-in step names the person alone. The same person's session without a workspace (a sign-in step, an invitation)
    // is SessionStateBoundaryMiddleware's to answer.
    private static bool IsSame(string named, Guid id) => Guid.TryParse(named, out var parsed) && parsed == id;
}
