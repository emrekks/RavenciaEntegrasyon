using MarketplaceHub.Api.Catalog;
using MarketplaceHub.Api.Common;
using MarketplaceHub.Infrastructure.Persistence;

namespace MarketplaceHub.Api.Security;

// What the platform administrator may ask in a firm's panel (SupportSessionService): he sees it and changes nothing, no invoice, order, price or
// setting. Closed is the default: a write passes only when it is named here or its endpoint is declared as a read with a body
// (WriteReasons.ReadOnly), so a new write is closed by itself. It stands before the role gate, which then judges what is left as for an
// administrator of the firm. Whatever passes runs on connections the database keeps read only (SupportView).
public sealed class SupportSessionMiddleware(RequestDelegate next)
{
    // The role his reads are judged by; ApiGate.Owner stays closed, and so does the Admin Paneli (no PlatformAdministratorClaim).
    public const string Role = "ADMINISTRATOR";
    public const string RefusedCode = "SUPPORT_VIEW_ONLY";
    public const string RefusedMessage = "Firmanın panelinde yalnız görebilirsin; işlemi firma yapar.";
    private const string ClosedReadMessage = "Bu bilgi firmanın panelinde sana açık değil.";
    public const string EndedCode = "SUPPORT_SESSION_ENDED";
    public const string EndedMessage = "Firmanın panelindeki süren doldu; kendi paneline dönüyorsun.";
    private const string Auth = "/api/v1/auth";
    private const string OrderPicture = "/api/v1/orders/product-image";
    private static readonly HashSet<(string Method, string Path)> Own = [("GET", $"{Auth}/csrf"), ("GET", $"{Auth}/me"), ("GET", $"{Auth}/contact"), ("POST", $"{Auth}/support/end"), ("POST", $"{Auth}/logout")];

    public async Task InvokeAsync(HttpContext context)
    {
        if (!IsSupport(context))
        {
            await next(context);
            return;
        }
        if (Own.Contains((context.Request.Method.ToUpperInvariant(), context.Request.Path.Value ?? string.Empty)))
        {
            await next(context);
            return;
        }
        var read = IsRead(context);
        if (!read || IsClosedRead(context))
        {
            await ApiProblems.WriteAsync(context, RefusedCode, read ? ClosedReadMessage : RefusedMessage, StatusCodes.Status403Forbidden);
            return;
        }
        // A read with a body keeps no answer for a repeat: that record would be a write.
        foreach (var name in ApiIdempotencyHeaderPolicy.HeaderNames) context.Request.Headers.Remove(name);
        using (SupportView.Begin()) await next(context);
    }

    internal static bool IsSupport(HttpContext context) => context.User.HasClaim(SessionAuthMiddleware.SupportClaim, "true");

    // The realtime connection only listens (OperationsHub has no method to call); its first step is a POST.
    private static bool IsRead(HttpContext context) =>
        HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)
        || context.Request.Path.StartsWithSegments(RoleAuthorizationMiddleware.HubPath, StringComparison.OrdinalIgnoreCase)
        || context.GetEndpoint()?.Metadata.GetMetadata<WriteIdempotency>()?.Reason == WriteReasons.ReadOnly;

    // Reads he does not need to look at the firm: his own account's, those that call a marketplace with the firm's key and spend its quota, and
    // whole lists as a file (customers, costs). An order's picture is open: it comes from what the panel has, and its last step, asking the
    // marketplace, is left out (OrderQueryService.ProductImageAsync).
    private static bool IsClosedRead(HttpContext context)
    {
        var path = context.Request.Path;
        return path.StartsWithSegments(Auth, StringComparison.OrdinalIgnoreCase)
            || RoleAuthorizationMiddleware.IsPlatformArea(path.Value)
            || context.GetEndpoint()?.Metadata.GetMetadata<LiveMarketplaceReadMetadata>() is not null && !path.StartsWithSegments(OrderPicture, StringComparison.OrdinalIgnoreCase)
            || path.Value?.TrimEnd('/').EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) == true;
    }

    // An ended support session: the sign-in, its end and what is open to anyone answer as to a signed-out browser.
    internal static bool AnswersWithoutSession(PathString path) =>
        path.StartsWithSegments(Auth, StringComparison.OrdinalIgnoreCase) ? !path.StartsWithSegments($"{Auth}/me", StringComparison.OrdinalIgnoreCase)
        : !path.StartsWithSegments("/api/v1", StringComparison.OrdinalIgnoreCase) && !path.StartsWithSegments(RoleAuthorizationMiddleware.HubPath, StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/api/v1/public", StringComparison.OrdinalIgnoreCase) || path.StartsWithSegments("/api/v1/hooks", StringComparison.OrdinalIgnoreCase);
}
