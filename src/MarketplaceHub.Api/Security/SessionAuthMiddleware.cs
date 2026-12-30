using System.Security.Claims;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Api.Security;

public sealed class SessionAuthMiddleware(RequestDelegate next)
{
    public const string ProductionCookieName = "__Host-MarketplaceHub";
    public const string PilotLocalCookieName = "MarketplaceHub-Session-PILOT-LOCAL";
    public const string MfaClaim = "mfa";
    // Only an active session of an account in iam.platform_administrators carries it; read again on every request.
    public const string PlatformAdministratorClaim = "platform_admin";
    // A support session (SupportSessionService): the platform administrator looks at the firm in tenant_id and is no member of it.
    // It never comes together with PlatformAdministratorClaim: the Admin Paneli is not reached from a firm's panel.
    public const string SupportClaim = "support";

    public async Task InvokeAsync(HttpContext context, AppDbContext db, TokenHasher hasher, TimeProvider timeProvider)
    {
        if (context.Request.Cookies.TryGetValue(CookieName(context), out var token))
        {
            // Session, user, membership, second-factor state and the platform right in one round trip (three before).
            var found = await Lookup(db, hasher.Hash(token)).SingleOrDefaultAsync(context.RequestAborted);
            var now = timeProvider.GetUtcNow();
            var session = found?.Session;
            if (found is not null && session is not null && session.State != SessionState.Revoked && session.ExpiresAt > now && session.AbsoluteExpiresAt > now
                && found.UserSessionVersion == session.SessionVersion && found.UserStatus == "ACTIVE")
            {
                // The browser holds a support session: it is that or nothing, never his own session or a membership instead.
                var support = session.SupportOfSessionId is not null;
                if (support && !(found.PlatformAdministrator && session.State == SessionState.Active && await SupportSessionService.IsGoodAsync(db, session, now, context.RequestAborted)))
                {
                    await EndedSupportAsync(context);
                    return;
                }
                // Before the idle clock below: a tab left open as someone else does not keep this person's session alive.
                if (!ScreenAccount.Matches(context.Request, session))
                {
                    await ApiProblems.WriteAsync(context, ScreenAccount.RefusalCode, ScreenAccount.Refusal, StatusCodes.Status401Unauthorized);
                    return;
                }
                var claims = new List<Claim>
                {
                    new(ClaimTypes.NameIdentifier, session.UserId.ToString()), new(ClaimTypes.Name, found.UserName ?? session.UserId.ToString()),
                    new("session_id", session.Id.ToString()), new("session_state", session.State.ToString()),
                    new(MfaClaim, found.TotpState == TotpState.Enabled ? "enabled" : "disabled")
                };
                if (support)
                {
                    claims.Add(new("tenant_id", session.TenantId!.Value.ToString()));
                    claims.Add(new(ClaimTypes.Role, SupportSessionMiddleware.Role));
                    claims.Add(new(SupportClaim, "true"));
                }
                else if (session.State == SessionState.Active && session.TenantId is Guid tenantId && found.Role is { } role)
                {
                    claims.Add(new("tenant_id", tenantId.ToString()));
                    claims.Add(new(ClaimTypes.Role, role.ToString().ToUpperInvariant()));
                }
                if (!support && session.State == SessionState.Active && found.PlatformAdministrator) claims.Add(new(PlatformAdministratorClaim, "true"));
                context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "ServerSession"));
                context.Items["UserSession"] = session;
                // A background poll (menu counters in a hidden tab) is not activity: it must not keep an idle session alive.
                var backgroundPoll = context.Request.Headers["X-Background-Poll"] == "1";
                if (!backgroundPoll
                    && (session.LastSeenAt is null
                        || session.LastSeenAt < now.AddMinutes(-5)))
                {
                    session.LastSeenAt = now; session.ExpiresAt = SessionLifetime.IdleExpiry(session,
                        now); await db.SaveChangesAsync(context.RequestAborted);
                    if (support) await SupportSessionService.KeepOwnAsync(db, session, SessionLifetime.IdleExpiry, now, context.RequestAborted);
                }
            }
            else if (session?.SupportOfSessionId is not null)
            {
                await EndedSupportAsync(context);
                return;
            }
        }
        await next(context);

        // What a signed-out browser may ask goes on without a session; every other call hears that the look at the firm is over, so its
        // screen goes back (POST /auth/support/end) instead of asking for a password.
        Task EndedSupportAsync(HttpContext ended) => SupportSessionMiddleware.AnswersWithoutSession(ended.Request.Path)
            ? next(ended)
            : ApiProblems.WriteAsync(ended, SupportSessionMiddleware.EndedCode, SupportSessionMiddleware.EndedMessage, StatusCodes.Status401Unauthorized);
    }

    // The session row is tracked: endpoints change it (state, session version) and save it.
    internal static IQueryable<SessionLookup> Lookup(AppDbContext db, string tokenHash) =>
        from session in db.UserSessions.AcrossTenants("UserSession@SessionAuthMiddleware.InvokeAsync")
        where session.TokenHash == tokenHash
        join user in db.Users on session.UserId equals user.Id
        select new SessionLookup
        {
            Session = session,
            UserSessionVersion = user.SessionVersion,
            UserStatus = user.Status,
            UserName = user.UserName,
            Role = db.TenantMemberships
                .Where(membership => membership.TenantId == session.TenantId && membership.UserId == session.UserId && membership.Status == RecordStatus.Active
                    && db.Tenants.Any(tenant => tenant.Id == membership.TenantId && tenant.Status == RecordStatus.Active))
                .Select(membership => (MembershipRole?)membership.Role)
                .FirstOrDefault(),
            TotpState = db.UserSecurities.Where(security => security.UserId == session.UserId).Select(security => (TotpState?)security.TotpState).FirstOrDefault(),
            PlatformAdministrator = db.PlatformAdministrators.Any(administrator => administrator.UserId == session.UserId && administrator.RevokedAt == null)
        };

    internal sealed class SessionLookup
    {
        public UserSession? Session { get; init; }
        public long UserSessionVersion { get; init; }
        public string? UserStatus { get; init; }
        public string? UserName { get; init; }
        public MembershipRole? Role { get; init; }
        public TotpState? TotpState { get; init; }
        public bool PlatformAdministrator { get; init; }
    }

    public static string CookieName(HttpContext context) =>
        string.Equals(context.RequestServices.GetRequiredService<IConfiguration>()["MARKETPLACEHUB_ENVIRONMENT"], "PILOT_LOCAL", StringComparison.OrdinalIgnoreCase) && !context.Request.IsHttps
            ? PilotLocalCookieName
            : ProductionCookieName;
}
