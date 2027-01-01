using System.Security.Claims;
using MarketplaceHub.Api.Catalog;
using MarketplaceHub.Api.Common;
using MarketplaceHub.Infrastructure.Persistence;

namespace MarketplaceHub.Api.Security;

// What the platform administrator may ask in a firm's panel (SupportSessionService): he sees it and changes the panel's settings that
// SupportSettings names, and nothing of the shop's own work: no order, return, invoice, product, price or stock (owner, 1 Jan 2027). Closed is
// the default: a write passes only when its address is named there or its endpoint is declared as a read with a body (WriteReasons.ReadOnly), so
// a new write is closed by itself. It stands before the role gate, which then judges what is left as for an administrator of the firm. A read
// runs on connections the database keeps read only (SupportView); a setting is recorded under his name (SupportSettingChanges).
public sealed class SupportSessionMiddleware(RequestDelegate next)
{
    // The role his reads are judged by; ApiGate.Owner stays closed, and so does the Admin Paneli (no PlatformAdministratorClaim).
    public const string Role = "ADMINISTRATOR";
    public const string RefusedCode = "SUPPORT_VIEW_ONLY";
    public const string RefusedMessage = "Mağazanın işini firma yapar; burada yalnız panel ayarlarını değiştirebilirsin.";
    private const string ClosedReadMessage = "Bu bilgi firmanın panelinde sana açık değil.";
    public const string EndedCode = "SUPPORT_SESSION_ENDED";
    public const string EndedMessage = "Firmanın panelindeki süren doldu; kendi paneline dönüyorsun.";
    private const string Auth = "/api/v1/auth";
    private const string OrderPicture = "/api/v1/orders/product-image";
    private static readonly HashSet<(string Method, string Path)> Own = [("GET", $"{Auth}/csrf"), ("GET", $"{Auth}/me"), ("GET", $"{Auth}/contact"), ("POST", $"{Auth}/support/end"), ("POST", $"{Auth}/logout")];

    public async Task InvokeAsync(HttpContext context, SupportSettingChanges changes)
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
        if (!read && SupportSettings.Of(context) is { } setting)
        {
            await ChangeAsync(context, setting, changes);
            return;
        }
        if (!read || IsClosedRead(context))
        {
            await ApiProblems.WriteAsync(context, RefusedCode, read ? ClosedReadMessage : RefusedMessage, StatusCodes.Status403Forbidden);
            return;
        }
        // A read with a body keeps no answer for a repeat: that record would be a write.
        foreach (var name in ApiIdempotencyHeaderPolicy.HeaderNames) context.Request.Headers.Remove(name);
        using (SupportView.Begin()) await next(context);
    }

    private async Task ChangeAsync(HttpContext context, SupportSettings.Setting setting, SupportSettingChanges changes)
    {
        if (!Guid.TryParse(context.User.FindFirstValue("tenant_id"), out var firm) || !Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var user))
        {
            await ApiProblems.WriteAsync(context, RefusedCode, RefusedMessage, StatusCodes.Status403Forbidden);
            return;
        }
        var (outcome, change) = await changes.BeginAsync(firm, user, SupportSettings.Store(context), setting.Label, setting.Always, context.TraceIdentifier, context.RequestAborted);
        if (outcome != SupportSettingStart.Begun)
        {
            await (outcome == SupportSettingStart.NotFound
                ? ApiProblems.WriteAsync(context, "RESOURCE_NOT_FOUND", "Bağlantı bulunamadı.", StatusCodes.Status404NotFound)
                : ApiProblems.WriteAsync(context, RefusedCode, RefusedMessage, StatusCodes.Status403Forbidden));
            return;
        }
        try
        {
            using (setting.Asks ? null : SupportView.WithoutRequests()) await next(context);
        }
        // Also when the request broke off: what it had saved by then is told.
        finally { await changes.EndAsync(change!, CancellationToken.None); }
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
